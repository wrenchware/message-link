using Microsoft.Extensions.DependencyInjection;
using MessageLink.App.Services;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.App;

// The invented inbox: conversations across the four services, a second Voice number's calls, and people for New chat. It is
// what the welcome's "Try sample conversations" shows in any build (SampleMode), and in development builds the sample
// preview (--shell-preview, tools\Run-DevBuild.ps1 -Preview), the Store screenshots (--store-shots) and the shell navigation probe
// (ShellNavigationProbe), which share these rows, ids and flags so their checks hold. No provider starts and nothing reaches a service:
// the reads come from here, and in the welcome's sample every send, reaction and new chat is refused in words. The development preview
// keeps its reactions until it closes, to try their motion with.
internal static partial class SampleConversations
{
#if DEBUG
    private static readonly string[] Arguments = Environment.GetCommandLineArgs();
    // --store-shots is the preview with invented but ordinary-looking people and conversations, for the Microsoft Store listing's
    // screenshots (tools\Run-DevBuild.ps1 -Preview -StoreShots). Same rows, flags and ids as the plain preview, so its checks hold; the
    // composer reads as ready, as it would with a real account, though nothing can be sent.
    public static bool StoreShots { get; } = Arguments.Contains("--store-shots");
    // The Store screenshots' recordings, Dad's voicemail and Courtney's voice message, which the app doesn't carry
    // (tools\StorePackage\Get-StoreClips.ps1, which tools\Run-DevBuild.ps1 -StoreShots runs and points this at).
    public static string? StoreClips { get; } = StoreShots &&
        Environment.GetEnvironmentVariable("MESSAGELINK_STORE_CLIPS") is { Length: > 0 } folder && Directory.Exists(folder) ? folder : null;
    public static bool DevelopmentPreview { get; } = StoreShots || Arguments.Contains("--shell-preview");
    public static bool Probe { get; } = Arguments.Contains("--shell-navigation-probe");
#else
    public static bool StoreShots => false;
    public static string? StoreClips => null;
    public static bool DevelopmentPreview => false;
    public static bool Probe => false;
#endif
    // The full set of rows and messages, connected: the welcome's sample or the development preview. The probe's rows are plain.
    public static bool Preview => SampleMode.Active || DevelopmentPreview;
    // The ordinary-looking people (StorePeople below), with three people's conversations merged: the welcome's sample, which a new
    // person and the Store's reviewer see, and the Store screenshots. The plain preview keeps "Sample 1" and its calls, which the
    // navigation probe and the preview's own counts are written against.
    public static bool Storefront => StoreShots || SampleMode.Active;
    public static bool Enabled => Preview || Probe;
    public static readonly Fixture Backend = new();

    // What the welcome's sample says in place of sending: in the composer, and wherever an action is refused.
    public const string NothingSent = "These are sample conversations. Nothing you write or do here is sent.";
    public const string ReactionNotSent = "Sample conversations: reactions aren't sent anywhere.";

    // The sample's whole composition: its ports and the client composed over them (SampleConversations.Ports.cs), and the Fixture's reads over the
    // decorators the app registers in place of the ones it would wrap, registered after the composition's so they are what is resolved. App calls this for
    // every run that is not a server's client; there is no other composition without a server.
    public static WindowClient Configure(ServiceCollection services)
    {
        if (Preview && !AppPaths.IsIsolated) throw new InvalidOperationException("Sample conversations require an isolated data root.");
        var client = AddPorts(services);
        // Reactions to try the reaction motion with: kept here, and shown until the preview closes.
        if (DevelopmentPreview) Presentation.ViewModels.ConversationViewModel.ReactionPredictionTimeout = TimeSpan.FromDays(1);
        // The ordinary-looking people show a merged conversation and search, so their reads pass the layers the app's own do: the merges
        // and the session's search index, which only ever holds these invented conversations.
        if (Storefront)
            services.AddSingleton<IChatReader>(sp => new Presentation.Services.MergedChatReader(
                new Presentation.Services.LocalSearchChatReader(Backend, sp.GetRequiredService<Presentation.Services.LocalSearchCatalog>(), Backend, Services.AppLog.Write),
                sp.GetRequiredService<Presentation.Services.MergedConversations>()));
        // The plain preview's one merged person (Casey Sample, PreviewMerges) reads through the merges too; its search stays as it was.
        else if (Preview)
            services.AddSingleton<IChatReader>(sp => new Presentation.Services.MergedChatReader(Backend, sp.GetRequiredService<Presentation.Services.MergedConversations>()));
        else services.AddSingleton<IChatReader>(Backend);
        // In place of the private reading gate's: the Fixture counts what reaches it, and the probe checks that nothing did.
        services.AddSingleton<IReadStateWriter>(Backend);
        services.AddSingleton<ITypingService>(Backend);
        return client;
    }

    // The preview's Hermes, in its port set (Ports): two made-up profiles, so Settings' Hermes card shows a service with more than one account; the Store's
    // pictures have one, behind their Hermes thread. "research" is the made-up thread in the inbox (HermesRows), "default" a second profile with no thread.
    // Nothing can be set up here. Not in the welcome's sample.
    private sealed class PreviewHermes : IHermesAccount
    {
        public HermesAccountState State { get; } = new("http://hermes.sample:8642", StoreShots ? [new HermesAgentState("default", null, "connected")]
            : [new HermesAgentState("research", "Research", "connected"), new HermesAgentState("default", null, "connected")]);
        public event EventHandler? Changed { add { } remove { } }
        public Task NewConversationAsync(string chatId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<string> AnswerApprovalAsync(string chatId, string messageId, bool approve, CancellationToken cancellationToken = default) =>
            Task.FromResult(approve ? MessageLink.Core.Messaging.AgentApprovalStates.Approved : MessageLink.Core.Messaging.AgentApprovalStates.Denied);
    }

    internal sealed class Fixture : IChatReader, IMessageSender, IReadStateWriter, ITypingService, IAccessTokenStore, IChatBackend, IMessageActions, IProviderConnectionState, IMediaReader
    {
        // Connected in the preview and the sample, so their reactions are offered (message actions wait for a connection); the probe's never is.
        public bool AnyConnected => Preview;
        public bool IsConnected(string chatId) => Preview;
        public bool IsScopeConnected(string scope) => Preview;
        // The preview's reactions: the six Google offers, one of this person's per message as Google allows (the sample messages
        // start with theirs on the first and last), kept only while the preview runs. Nothing reaches a service.
        private static readonly string[] SampleReactions = ["👍", "❤️", "😂", "😮", "😢", "🙏"];
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> myReactions = new();
        private string Mine(string messageId) => myReactions.TryGetValue(messageId, out var key) ? key
            : messageId.EndsWith(":message:0", StringComparison.Ordinal) ? "👍" : messageId.EndsWith(":message:2", StringComparison.Ordinal) ? "❤️" : "";
        public bool HasLocalActionOptions => true;
        public Task<MessageActionOptions> GetOptionsAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
        {
            var mine = Mine(messageId);
            return Task.FromResult(new MessageActionOptions(false, [.. SampleReactions.Where(key => key != mine)], mine.Length > 0 ? [mine] : [], AnyReaction: true));
        }
        // The welcome's sample says it sends nothing, so a reaction is refused in words rather than shown as if it went somewhere.
        public Task ReactAsync(string chatId, string messageId, string reaction, bool remove, CancellationToken cancellationToken = default)
        {
            if (SampleMode.Active) return Task.FromException(new SendException(false, Sentence.Of(ReactionNotSent)));
            myReactions[messageId] = remove ? "" : reaction;
            return Task.CompletedTask;
        }
        public Task<SendReceipt> ReplyAsync(string chatId, string messageId, string text, CancellationToken cancellationToken = default) { Sends++; return Refused<SendReceipt>(); }

        public readonly ChatAccount[] Accounts = [.. new[] { "Messenger", "Google Messages", "Google Voice", "Instagram" }
            .Select((network, i) => new ChatAccount("sample-account:" + i, network, !Preview ? "Sample account" : network == "Google Voice" ? "Google Voice (202) 555-0100" : network,
                "connected", "sample", "local")),
            .. Preview && !Storefront ? [new ChatAccount(GoogleVoiceIds.Account(CallsKey), GoogleVoiceIds.Network, "Google Voice (202) 555-0170", "connected", "sample", "local")] : Array.Empty<ChatAccount>()];
        public readonly ChatSummary[] Rows = Preview ? [.. MakePreviewRows(), .. StoreShots ? HermesRows : Storefront ? Array.Empty<ChatSummary>() : [.. CallRows, .. HermesRows]] :Enumerable.Range(0, 16).Select(i => new ChatSummary("synthetic:" + i, "fixture", "Sample " + (i + 1),
            "Messenger", "single", DateTimeOffset.UtcNow.AddMinutes(-i), i % 3 == 0 ? 2 : 0, false, i == 0, false, false, null, null,
            [], null, null, ChatCapabilities.Unknown, [], 1, AvatarColor: i % 2 == 0 ? "#146C94" : "#7359A5")).ToArray();

        // A second Voice number's calls, as Voice lists them, each a thread of its own: one person with texts, a missed call and an answered
        // one; one who only left a voicemail; one who was only called. The answered and outgoing calls show only under Calls. Not in the
        // Store screenshots.
        private const string CallsKey = "2025550170000000";
        private static readonly DateTimeOffset CallsNow = DateTimeOffset.UtcNow;
        private static readonly ChatSummary[] CallRows =
        [
            VoiceRow("t.+12025550171", 1, -30, 0, null),
            VoiceRow("c.sample-missed", 1, -8, 1, "missed"),
            VoiceRow("c.sample-answered", 1, -50, 0, "incoming"),
            VoiceRow("c.sample-voicemail", 2, -20, 1, "voicemail"),
            VoiceRow("c.sample-outgoing", 3, -45, 0, "outgoing"),
        ];
        private static ChatSummary VoiceRow(string thread, int person, int minutes, int unread, string? call)
        {
            var id = GoogleVoiceIds.Qualify(CallsKey, thread);
            ChatParticipant who = new(GoogleVoiceIds.Qualify(CallsKey, $"person:+1202555017{person}"), "Sample caller " + person, null, false, $"+1202555017{person}");
            return new(id, GoogleVoiceIds.Account(CallsKey), who.DisplayName, GoogleVoiceIds.Network, "single", CallsNow.AddMinutes(minutes), unread,
                false, false, false, false, null, CallMessages(id)[^1], [], null, null, GoogleVoiceIds.Capabilities, [who], 1,
                AvatarColor: "#2E7D5B", IsCallHistory: call is not null);
        }
        private static ChatMessage[] CallMessages(string chatId)
        {
            ChatMessage Note(string id, int minutes, string text, string type, bool mine, string? kind) => new(chatId + ":" + id, chatId,
                mine ? "sample-self" : "sample-caller", mine ? "You" : "Sample caller", CallsNow.AddMinutes(minutes), (CallsNow.AddMinutes(minutes).UtcTicks).ToString("D19"),
                text, type, mine, false, false, null, null, [], [], new(mine ? "SUCCESS" : null, null, null, null, new Dictionary<string, bool?>()), CallKind: kind);
            var thread = GoogleVoiceIds.Parse(chatId)?.Id ?? "";
            return thread switch
            {
                "t.+12025550171" => [Note("1", -40, "Is the dishwasher still for sale?", "text", false, null), Note("2", -35, "It is, want to come see it?", "text", true, null),
                    Note("3", -30, "Yes, I'll call you this afternoon", "text", false, null)],
                "c.sample-missed" => [Note("call", -8, "Missed voice call", "system", false, "missed")],
                "c.sample-answered" => [Note("call", -50, "Voice call · 3m 36s", "system", false, "incoming")],
                "c.sample-voicemail" => [Note("call", -20, "Hi, this is a sample voicemail transcript. Call me back when you can.", "text", false, "voicemail")],
                "c.sample-outgoing" => [Note("call", -45, "Voice call · 1m 2s", "system", true, "outgoing")],
                _ => [],
            };
        }
        // A made-up Hermes profile's thread (protocol 31): a repeat's prompt drawn as its small "Scheduled:" line, a New conversation line, a reply.
        // The Store screenshots have their own: the default profile's thread, planning Kyle's lake trail hike.
        private static readonly string HermesChat = StoreShots ? "hermes:default" : "hermes:research";
        private static readonly string HermesTitle = StoreShots ? "Hermes" : "Research";
        private static readonly ChatSummary[] HermesRows =
        [
            new(HermesChat, HermesChat + ":account", HermesTitle, HermesIds.Network, "single", CallsNow.AddMinutes(StoreShots ? -2 : -3), StoreShots ? 0 : 1, false, false, false, false, null,
                HermesMessages()[^1], [], null, null, new ChatCapabilities(null, null, null, null, false, false, 32000),
                [new(HermesChat + ":agent", HermesTitle, null, false), new(HermesChat + ":me", "You", null, true)], 2),
        ];
        private static ChatMessage[] HermesMessages()
        {
            ChatMessage Line(string id, int minutes, string text, string? type, bool mine) => new(HermesChat + ":" + id, HermesChat, HermesChat + (mine ? ":me" : ":agent"),
                mine ? null : HermesTitle, CallsNow.AddMinutes(minutes), CallsNow.AddMinutes(minutes).UtcTicks.ToString("D19"), text, type, mine, false, false, null, null, [], [],
                new(mine ? "SUCCESS" : null, null, null, null, new Dictionary<string, bool?>()));
            if (StoreShots)
                return [Line("5a3c000000000001", -600, "Morning brief", "scheduled", true),
                    Line("5a3c000000000002", -599, "Good morning. Dry and mild today, with a light breeze after noon. Two things on your list: book club on Sunday, and Dad's dinner at five.", null, false),
                    Line("5a3c000000000003", -30, "Plan Saturday's hike to the lake trail with Kyle. What should I bring?", null, true),
                    Line("5a3c000000000004", -28, "## Saturday at the lake trail\n\nDry and **62°F** at the trailhead in the morning, with wind after 2:00, so start early.\n\n| Time | Plan |\n|:--|:--|\n| 6:00 | Kyle picks you up |\n| 7:15 | Start at the trailhead |\n| 11:00 | Lunch at the lake |\n\n**Bring:**\n\n- Water, 2 liters each\n- A warm layer for the top\n- Sunscreen and a hat\n\nI've added it to your calendar for 6:00.", null, false),
                    Line("5a3c000000000005", -6, "My photos folder is a mess. Sort last year's by month and tell me what you did.", null, true),
                    Held("5a3c000000000006", -5, "Move-Item ~/Pictures/2025/*.jpg -Destination ~/Pictures/2025/<month>", "moves 1,307 files", AgentApprovalStates.Approved),
                    Line("5a3c000000000007", -2, "## 2025 photos, sorted\n\nMoved **1,284 photos** into 12 folders, one for each month. Nothing was deleted.\n\n| Month | Photos |\n|:--|--:|\n| June | 312 |\n| July | 268 |\n| December | 194 |\n| Other 9 months | 510 |\n\nHere's what I ran:\n\n```powershell\nGet-ChildItem ~/Pictures/2025 -File | ForEach-Object {\n    $month = $_.LastWriteTime.ToString('MM MMMM')\n    New-Item -ItemType Directory -Force \"~/Pictures/2025/$month\" | Out-Null\n    Move-Item $_.FullName \"~/Pictures/2025/$month\"\n}\n```\n\n> 23 photos had no date, so I left them in **Unsorted**.", null, false)];
            // A command held for approval (protocol 32): one answered earlier, and one still waiting, whose Approve and Deny answer nothing real.
            ChatMessage Held(string id, int minutes, string command, string? reason, string state) =>
                Line(id, minutes, "Hermes needs your approval to run a command.", "approval", false) with
                { Approval = new(command, reason, state, state == AgentApprovalStates.Pending ? CallsNow.AddMinutes(30) : CallsNow.AddMinutes(minutes + 5)) };
            return [Line("5a3c000000000001", -180, "Morning brief", "scheduled", true),
                // Replies in Markdown, as Hermes writes them (MessageBubble.Markdown).
                Line("5a3c000000000002", -179, "## Good morning\n\nRain until noon, then **clear**. Two meetings today:\n\n| Time | Meeting |\n|:--|:--|\n| 10:00 | Standup |\n| 2:30 | Design review |\n\n> Bring an umbrella for the walk in.", null, false),
                Line("5a3c000000000003", -60, "New conversation", "system", false),
                Line("5a3c000000000006", -40, "Clear out the old sourdough photos in my downloads folder.", null, true),
                Held("5a3c000000000007", -40, "rm -rf ~/Downloads/sourdough-2025", "recursive delete", AgentApprovalStates.Approved),
                Line("5a3c000000000008", -39, "Done. The folder is gone, 14 photos in all.", null, false),
                Line("5a3c000000000004", -5, "What's a good name for a sourdough starter? Save the list to my notes.", null, true),
                Line("5a3c000000000005", -3, "A few favorites:\n\n1. **Clint Yeastwood**, the classic\n2. **Bread Pitt**\n   - *Dough-ver* is close behind\n\nI'll save them to `~/notes/starter-names.md`:\n\n```sh\necho \"Clint Yeastwood, Bread Pitt, Dough-ver\" >> ~/notes/starter-names.md\n```", null, false),
                Line("5a3c00000000000a", -2, "Send this to the bakery:\n\n**A message for them:**\n\n> Hi Sam,\n>\n> The starter you sold me has gone quiet. The care sheet at https://example.com/starter-care says to feed it twice a day. Should I warm it up first?\n>\n> Thanks,\n> Alex\n\nThe old care page (http://…:8080) is gone, so I left it out.\n\nHere it is again as plain text:\n\n```\nHi Sam,\n\nThe starter you sold me has gone quiet. The care sheet at https://example.com/starter-care says to feed it twice a day. Should I warm it up first?\n\nThanks,\nAlex\n```\n\n> Quote line with http://10.1.1.1:65001 and an ellipsis…", null, false),
                Held("5a3c000000000009", -3, "echo \"Clint Yeastwood, Bread Pitt, Dough-ver\" >> ~/notes/starter-names.md", "write to a file outside the workspace",
                    AgentApprovalStates.Pending)];
        }
        public int Reads, Sends, Typing;
        public Task<BackendInfo> DiscoverAsync(CancellationToken cancellationToken = default) => Task.FromResult(new BackendInfo("Sample preview", "", false));
        public Task<IReadOnlyList<ChatAccount>> GetAccountsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ChatAccount>>(Accounts);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatSummary>(Rows, false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Rows.First(row => row.Id == chatId));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatMessage>(!Preview ? [] : chatId == HermesChat ? HermesMessages() : GoogleVoiceIds.Parse(chatId) is { Key: CallsKey } ? CallMessages(chatId) : SampleMessages(chatId), false, null, null));
        // The plain preview's services repeat in the accounts' order, with groups at 2, 7 and 12, 13 and 14 archived and 15 spam; the
        // ordinary-looking people say each of theirs outright (StorePeople).
        private static readonly string[] Networks = ["Messenger", "Google Messages", "Google Voice", "Instagram"];
        private static ChatSummary[] MakePreviewRows() => Storefront ? [.. StorePeople.Select(StoreRow)] : [.. Enumerable.Range(0, 16).Select(i =>
        {
            var network = Networks[i % 4];
            var id = "synthetic:" + i;
            var group = i % 5 == 2;
            IReadOnlyList<ChatParticipant> members = !group ? [] : [new("sample-a", "Sample A"), new("sample-b", "Sample B"), new("sample-c", "Sample C")];
            return new ChatSummary(id, "sample-account:" + i % 4, group ? "Sample group " + (i + 1) : "Sample " + (i + 1), network,
                group ? "group" : "single", DateTimeOffset.UtcNow.AddMinutes(-i), i % 3 == 0 ? 2 : 0, false, i == 0, i is 13 or 14,
                false, null, SampleMessages(id)[^1], [], null, null, ChatCapabilities.Unknown, members, group ? 3 : 1,
                AvatarColor: i % 2 == 0 ? "#146C94" : "#7359A5", IsEncrypted: network == "Messenger" ? true : null, IsSpam: i == 15);
        }), .. TwinRows()];

        // The plain preview's merged person: an RCS conversation and two Google Voice ones at two numbers on the one
        // Voice account, as with someone who texts from two numbers. Send using then has two Google Voice routes told apart by number,
        // and the header's link badge counts them all. A Messenger and an Instagram chat put every service in the one merge,
        // so Send using shows each service's mark. Merged by the loader (PreviewMerges); never in the Storefront.
        // Built only for the plain preview: a Storefront row's messages come from StorePeople, by its number.
        private static ChatSummary[] TwinRows() =>
        [
            TwinRow(16, "Google Messages", "+12025550181", 21, "RCS"),
            TwinRow(17, "Google Voice", "+12025550181", 19, null),
            TwinRow(18, "Google Voice", "+12025550182", 17, null),
            TwinRow(19, "Messenger", null, 30, null),
            TwinRow(20, "Instagram", null, 45, null),
        ];
        public static readonly (string Title, int[] Rows)[] PreviewMerges = [("Casey Sample", [16, 17, 18, 19, 20])];
        // Messenger and Instagram know a person by account, not number.
        private static ChatSummary TwinRow(int i, string network, string? phone, int minutes, string? transport)
        {
            var id = "synthetic:" + i;
            return new ChatSummary(id, "sample-account:" + Array.IndexOf(Networks, network), "Casey Sample", network, "single",
                DateTimeOffset.UtcNow.AddMinutes(-minutes), 0, false, false, false, false, null, SampleMessages(id)[^1], [], null, null,
                ChatCapabilities.Unknown, [new("preview-twin-" + i, "Casey Sample", Phone: phone)], 1, AvatarColor: "#2E7D5B",
                IsEncrypted: network == "Messenger" ? true : null, ExpectedTransport: transport);
        }
        private static ChatMessage[]? TwinMessages(string chatId) => chatId switch
        {
            "synthetic:16" => Twin(chatId, 21, ("Landed, grabbing my bag", false), ("See you at arrivals", true)),
            "synthetic:17" => Twin(chatId, 19, ("Texting from my work line today", false)),
            // The newest incoming message, so the composer starts on this number.
            "synthetic:18" => Twin(chatId, 17, ("New number, it's Casey. Save this one", false)),
            "synthetic:19" => Twin(chatId, 30, ("Sent you the flight times here too", false), ("Got them, thanks", true)),
            "synthetic:20" => Twin(chatId, 45, ("The view from the window seat", false)),
            _ => null,
        };
        private static ChatMessage[] Twin(string chatId, int minutes, params (string Text, bool Mine)[] lines) => [.. lines.Select((line, i) => new ChatMessage(
            chatId + ":message:" + i, chatId, line.Mine ? "sample-self" : "preview-twin", line.Mine ? "You" : "Casey Sample",
            DateTimeOffset.UtcNow.AddMinutes(-minutes - (lines.Length - 1 - i)), i.ToString(), line.Text, "text", line.Mine, false, false, null, null, [], [],
            new("sent", 1, true, null, new Dictionary<string, bool?>())))];
        private static readonly string[] StoreColours = ["#146C94", "#7359A5", "#2E7D5B", "#B5562F"];
        private static ChatSummary StoreRow(StoreChat chat, int i)
        {
            var id = "synthetic:" + i;
            var group = chat.Members.Length > 0;
            // One person is one number and one colour on every service they appear on, keyed by their first row.
            var person = Array.FindIndex(StorePeople, other => other.Name == chat.Name);
            // A one-to-one chat names its person, as a provider's does; merging needs one (MergedConversations.CanMerge).
            // Google and Voice people have invented 555 numbers, which the conversation header leads with.
            var phone = chat.Network is "Google Messages" or "Google Voice" ? $"+1202555{100 + person:D4}" : null;
            IReadOnlyList<ChatParticipant> members = group
                // A member's face is a provider's picture as far as the group's picture is concerned (ReadImageAsync).
                ? [.. chat.Members.Select((member, index) => new ChatParticipant("store-member-" + i + "-" + index, member, StoreFace + member))]
                : [new("store-person-" + i, chat.Name, Phone: phone)];
            return new ChatSummary(id, "sample-account:" + Array.IndexOf(Networks, chat.Network), chat.Name, chat.Network,
                group ? "group" : "single", DateTimeOffset.UtcNow.AddMinutes(-chat.MinutesAgo), chat.Unread, false, false, chat.Archived,
                false, null, SampleMessages(id)[^1], [], null, null, ChatCapabilities.Unknown, members, group ? members.Count : 1,
                AvatarColor: StoreColours[person % StoreColours.Length], IsEncrypted: chat.Network == "Messenger" ? true : null, IsSpam: chat.Spam,
                // Google conversations on both routes, so bubbles and the composer show both routes' colours.
                ExpectedTransport: chat.Network == "Google Messages" ? chat.Transport ?? "SMS" : null,
                // A voicemail is a thread of its own, as Voice lists one, which a merge takes in with the person's texts.
                IsCallHistory: chat.Lines.Any(line => line.Call is not null));
        }
        private static ChatMessage[] SampleMessages(string chatId)
        {
            if (Storefront)
            {
                var row = StorePeople[int.Parse(chatId[(chatId.LastIndexOf(':') + 1)..])];
                // A voice message with no words is left out where there is no recording to play (the welcome's sample).
                var lines = row.Lines.Where(line => line.Text.Length > 0 || line.Photo is not null || StoreClips is not null).ToArray();
                string Sender(Line line) => "sample-person-" + (line.From ?? (row.Members.Length > 0 ? row.Members[0] : row.Name));
                return [.. lines.Select((line, i) => new ChatMessage(
                    chatId + ":message:" + i, chatId, line.Mine ? "sample-self" : Sender(line),
                    line.Mine ? "You" : line.From ?? row.Name, DateTimeOffset.UtcNow.AddMinutes(-row.MinutesAgo - (lines.Length - 1 - i) * 3), i.ToString(),
                    line.Text, "text", line.Mine, false, false, null, null,
                    line.Photo is { } photo ? [new MessageAttachment("Photo", "img", "image/jpeg", null, false, false, false, StorePhoto + photo, Width: 1024, Height: 768)]
                    // A voice message or a voicemail's recording, as the services hand them over: only Google Voice marks a
                    // voicemail as a voice note, which waits for Play; a Messenger voice message is plain audio named as one.
                    : line.Audio is { } audio && StoreClips is not null ? [new MessageAttachment(line.Call is null ? "Voice message" : $"Voicemail from {row.Name}.wav", "audio", "audio/wav", null,
                        line.Call is not null, false, false, StoreAudio + audio, DurationSeconds: line.Seconds)] : [],
                    // A reaction on one of mine is theirs; on one of theirs, mine.
                    line.Reaction is { } reaction ? [new MessageReaction(reaction, line.Mine ? Sender(line) : Presentation.Services.ReactionPrediction.LocalSelf)] : [],
                    new("sent", 1, true, null, new Dictionary<string, bool?>()), CallKind: line.Call))];
            }
            if (TwinMessages(chatId) is { } twin) return twin;
            return [.. Enumerable.Range(0, 3).Select(i => new ChatMessage(
            chatId + ":message:" + i, chatId, i == 1 ? "sample-self" : "sample-person", i == 1 ? "You" : "Sample contact",
            DateTimeOffset.UtcNow.AddMinutes(i - 3), i.ToString(), i switch
            {
                0 => "These are sample conversations for previewing the layout.",
                1 => "Try selecting two services and three labels in the filters above.",
                _ => "You can also collapse the list and try Back and Forward.",
            }, "text", i == 1, false, false, null, null, [], i switch
            {
                // Reactions to preview: one person's on the first, two people's alike on the last (the count).
                0 => [new MessageReaction("👍", Presentation.Services.ReactionPrediction.LocalSelf)],
                2 => [new MessageReaction("❤️", Presentation.Services.ReactionPrediction.LocalSelf), new MessageReaction("❤️", "sample-person")],
                _ => [],
            }, new("sent", 1, true, null, new Dictionary<string, bool?>())))];
        }

        // Photo names a picture in Assets\SamplePhotos, and Audio a recording in StoreClips (Seconds long); Reaction is the other side's on this line;
        // Call makes it a Voice call record ("voicemail").
        private sealed record Line(string Text, bool Mine = false, string? From = null, string? Photo = null, string? Reaction = null,
            string? Audio = null, int Seconds = 0, string? Call = null);
        private sealed record StoreChat(string Name, string Network, int MinutesAgo, Line[] Lines, string[] Members, int Unread = 0,
            bool Archived = false, bool Spam = false, string? Transport = null);
        // Invented people for the welcome's sample and the Store screenshots, on all four services. Becca, Kyle Brennan and Dad each
        // have conversations on more than one service, merged as a person would merge them (StoreMerges); Becca's is the one opened first.
        // The list shows thirteen: twenty-one rows, less two archived, one spam and five merged away.
        private static readonly StoreChat[] StorePeople =
        [
            new("Becca", "Messenger", 1, [new("Are we still on for tonight?"), new("Of course! Kyle might join us too", true),
                new("Already know what I'm ordering 🍜", Photo: "thai", Reaction: "❤️")], []),
            new("Greg Ostrowski", "Google Messages", 4, [new("Slides for Thursday are in the shared folder"),
                new("Thanks, I'll go through them tonight", true, Reaction: "👍"), new("Can you take the budget part?")], [], Transport: "RCS"),
            new("Book club", "Messenger", 9, [new("Chapter 12 has the twist, no spoilers!", From: "Deb"), new("I'm only on chapter 9 😅", true),
                new("No reading ahead 👀", From: "Marisol"), new("Next meeting at my place on Sunday?", From: "Joanne")], ["Deb", "Marisol", "Joanne"], Unread: 2),
            new("Kyle Brennan", "Instagram", 15, [new("Worth the 6 a.m. start", Photo: "hike", Reaction: "😮"), new("The view at the top was unreal", true),
                new("Lake trail next?", Photo: "lake")], []),
            new("Danielle", "Google Voice", 22, [new("Running 10 minutes late, start without me"), new("No problem, see you soon", true)], []),
            new("Grandma", "Google Messages", 40, [new("Happy birthday, Grandma! Love you ❤️", true),
                new("Thank you for the flowers, sweetheart. They're beautiful", Photo: "flowers", Reaction: "❤️")], []),
            new("Dad", "Google Voice", 55, [new("Meet Biscuit 🐶", Photo: "biscuit"), new("WHAT. When can I meet him?", true),
                new("Sunday dinner?", Reaction: "👍")], []),
            new("Soccer parents", "Google Messages", 70, [new("Practice moved to 5:30 on Wednesday", From: "Rob"),
                new("I can do carpool this week", From: "Heather"), new("Thanks, that helps a lot", true)], ["Heather", "Rob", "Wendy"], Transport: "RCS"),
            new("Tommy", "Instagram", 95, [new("Did you see the game last night?"), new("That last-minute goal 🤯")], []),
            new("Courtney McBride", "Messenger", 130, [new("Sending the photos from the wedding now", Photo: "wedding"),
                new("You two look so happy!", true, Reaction: "❤️"), new("", Audio: "courtney", Seconds: 7)], []),
            new("Jess", "Instagram", 180, [new("Happy Friday! Coffee next week?")], []),
            new("Lakeside Dental", "Google Voice", 240, [new("Lakeside Dental: your cleaning is Thursday at 10:30 AM. Reply C to confirm."),
                new("C", true)], []),
            new("Climbing crew", "Instagram", 300, [new("Gym at 6 tomorrow?", From: "Shauna"), new("I'm in", From: "Marco"), new("Count me in", true)],
                ["Shauna", "Pete", "Marco"]),
            new("Mike Dunbar", "Messenger", 2000, [new("Thanks again for the help with the move")], [], Archived: true),
            new("Amanda Pickett", "Google Messages", 3000, [new("We should plan a reunion")], [], Archived: true),
            new("Prize Center", "Google Messages", 4000, [new("Congratulations! You've won a gift card. Claim now")], [], Spam: true),
            new("Becca", "Google Messages", 45, [new("Booked the Thai place for 7:00 🎉", true), new("Here's the address: 214 5th Ave"),
                new("Parking is around the back")], [], Transport: "RCS"),
            new("Becca", "Instagram", 1300, [new("This Thai place just opened on 5th 😍"), new("Okay, we have to go", true),
                new("Tomorrow night?")], []),
            new("Kyle Brennan", "Messenger", 360, [new("Up for a hike Saturday?"), new("Always. Early start?", true), new("Pick you up at 6")], []),
            new("Dad", "Google Messages", 200, [new("Call me when you land"), new("Will do, boarding now", true)], []),
            new("Dad", "Google Voice", 35, [new("Hey, it's Dad. Your mother and I are doing Sunday dinner around five. Bring Biscuit's tennis ball. Call me back.",
                Audio: "dad-voicemail", Seconds: 9, Call: "voicemail")], [], Unread: 1),
        ];
        // The merged people, by their rows above; the first is opened first. Dad's takes in his voicemail (row 20).
        public static readonly (string Title, int[] Rows)[] StoreMerges = [("Becca", [0, 16, 17]), ("Kyle Brennan", [3, 18]), ("Dad", [6, 19, 20])];

        // The sample's pictures, which the app carries (MessageLink.App.csproj): a photo in a conversation, and a group member's face,
        // which the app asks for as a provider's avatar (its source). The Store screenshots' recordings are StoreClips' "audio-<name>.wav".
        private const string StorePhoto = "store-photo:", StoreFace = "store-face:", StoreAudio = "store-audio:";
        public async Task<byte[]> ReadImageAsync(MessageAttachment attachment, CancellationToken cancellationToken = default, bool inline = false) =>
            attachment.Id is { } id && id.StartsWith(StorePhoto, StringComparison.Ordinal)
                ? await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Assets", "SamplePhotos", id[StorePhoto.Length..] + ".jpg"), cancellationToken)
            : attachment.Id is { } clip && clip.StartsWith(StoreAudio, StringComparison.Ordinal) && StoreClips is { } folder
                ? await File.ReadAllBytesAsync(Path.Combine(folder, "audio-" + clip[StoreAudio.Length..] + ".wav"), cancellationToken)
            : attachment.SourceUrl is { } source && source.StartsWith(StoreFace, StringComparison.Ordinal) && Face(source[StoreFace.Length..]) is { } face
                ? await File.ReadAllBytesAsync(face, cancellationToken)
            : throw new InvalidOperationException("No sample picture.");
        // A person's face is the file named after their first name. Greg Ostrowski, Mike Dunbar and Amanda Pickett have none and show
        // initials, as many contacts do; businesses keep the app's own.
        public static string? Face(string name) =>
            Path.Combine(AppContext.BaseDirectory, "Assets", "SampleFaces", name.Split(' ')[0].ToLowerInvariant() + ".jpg") is var path && File.Exists(path) ? path : null;
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("synthetic-shell-navigation");
        // The composer says why it cannot send: the welcome's sample in plain words, the development preview and the probe in their own.
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SendPermission(StoreShots, StoreShots ? Sentence.Of("") : SampleMode.Active ? Sentence.Of(NothingSent) : Sentence.Of("Synthetic preview")));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) { Sends++; return Refused<SendReceipt>(); }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => Refused<ChatMessage>();
        public Task<bool> CanMarkReadAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task MarkReadAsync(string chatId, string messageId, CancellationToken cancellationToken = default) { Reads++; return Refused<bool>(); }
        public bool CanReceive => false;
        public bool CanSend => false;
        public async IAsyncEnumerable<TypingUpdate> WatchAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default) { await Task.CompletedTask; yield break; }
        public Task SetTypingAsync(string chatId, bool isTyping, CancellationToken cancellationToken = default) { Typing++; return Task.CompletedTask; }

        // A send the composer let through anyway (none should) is refused in the sample's words: a failure a person can read, never an
        // exception's. The probe keeps its own words, which it counts on.
        private static Task<T> Refused<T>() => Task.FromException<T>(SampleMode.Active
            ? new SendException(false, Sentence.Of(NothingSent)) : new InvalidOperationException("The shell probe cannot send."));
    }

    // New chat in the sample: invented people at 555-01xx numbers, so the pane can be tried without any account. Google Messages and Voice
    // each know some of them, as the phone's list and the Google account's contacts do; nothing is started or sent.
    internal sealed class PreviewContacts(Fixture fixture) : IContactBackend, IGroupBackend, IGroupManagement, IDirectChatLookup
    {
        private static readonly (string Network, string Name, string Phone)[] People =
        [
            ("Google Messages", "Aaron Sample", "2025550122"), ("Google Voice", "Aaron Sample", "+12025550122"),
            ("Google Messages", "Bea Phoneonly", "+12025550133"), ("Google Messages", "Store Alerts", "61864"),
            ("Google Voice", "Jim Voiceonly", "+12025550111"), ("Google Voice", "Jimena Voiceonly", "+12025550144"),
            ("Messenger", "Jim Messenger", ""), ("Instagram", "Jim Instagram", ""),
        ];
        private string? NetworkOf(string accountId) => fixture.Accounts.FirstOrDefault(account => account.Id == accountId)?.Network;
        public Task<ContactOptions> GetContactOptionsAsync(string accountId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ContactOptions(true, true, "Sample people: try Jim, Aaron, Bea or Store."));
        public Task<IReadOnlyList<ContactPerson>> FindContactsAsync(string accountId, string query, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ContactPerson>>([.. People
                .Where(person => person.Network == NetworkOf(accountId) && person.Name.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase))
                .Select(person => person.Phone.Length > 0
                    ? new ContactPerson(accountId, person.Phone, person.Name, null, person.Phone, null, false)
                    : new ContactPerson(accountId, "sample-" + person.Name, person.Name, person.Name.Replace(' ', '.').ToLowerInvariant(), null, null, false))]);
        public Task<ChatSummary> StartDirectAsync(ContactPerson contact, bool allowInvite, CancellationToken cancellationToken = default) =>
            Task.FromException<ChatSummary>(new SendException(false, ServiceTags.All.FirstOrDefault(tag => tag.Name == NetworkOf(contact.AccountId)) is { } service
                ? (Sentence)$"Sample conversations: no {service} chat is started with {contact}, and nothing is sent."
                : (Sentence)$"Sample conversations: no  chat is started with {contact}, and nothing is sent."));
        public ChatSummary? FindDirectChat(ContactPerson contact) => null;
        public Task<GroupOptions> GetGroupOptionsAsync(string accountId, CancellationToken cancellationToken = default) =>
            Task.FromResult(NetworkOf(accountId) == "Google Voice" ? new GroupOptions(false, $"Google Voice group texts can't be started from New chat yet.")
                : new GroupOptions(true, $"Start the chat, or add more people for a group.", Maximum: 20));
        public Task<ChatSummary> CreateGroupAsync(string accountId, IReadOnlyList<ContactPerson> people, string title, CancellationToken cancellationToken = default) =>
            Task.FromException<ChatSummary>(new SendException(false, $"Sample conversations: no group is created, and nothing is sent."));
        // A sample group's name and people are never changed.
        public int GroupNameMaximum => 100;
        public int AddMaximum => 20;
        public bool IsMember(ChatSummary chat, ContactPerson person) => chat.Participants.Any(member => member.Id == person.Id);
        public Task<ChatSummary> RenameGroupAsync(string chatId, string title, CancellationToken cancellationToken = default) => Refuse<ChatSummary>();
        public Task<ChatSummary> AddGroupMembersAsync(string chatId, IReadOnlyList<ContactPerson> people, CancellationToken cancellationToken = default) => Refuse<ChatSummary>();
        public Task<ChatSummary> RemoveGroupMemberAsync(string chatId, string personId, CancellationToken cancellationToken = default) => Refuse<ChatSummary>();
    }
}
