using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using MessageLink.App.Services;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Protocol;
using Frames = MessageLink.Protocol.Frames;

// The serializing in-process transport and the conformance of its proxies (for the read-only methods): a fake of the
// ports with synthetic data is called directly and through proxy -> loopback text frames -> dispatcher, and the two
// must agree on results, errors and cancellation. Nothing here touches a provider or a real store.
internal static class ProtocolTransportChecks
{
    public static async Task RunAsync()
    {
        await ConformanceAsync();
        await NullAnswersAsync();
        await ErrorsAsync();
        await HandshakeAsync();
        await RequestRulesAsync();
        await CancellationAsync();
        await LateCancelAsync();
        await ConcurrencyAsync();
        await ClosedConnectionAsync();
        await CapabilitiesAsync();
        await MeasurementLinesAsync();
        await LatencyAsync();
    }

    // ---- The fake: synthetic answers that echo what they were asked, so a mixed-up argument shows in the result ----

    internal sealed class Fake : IChatBackend, IChatReader, ILinkPreviewLoader, IMessageSender, IReadStateWriter, IMessageActions, IMessageMutations,
        IChatSettingsBackend, IChatDeletion, IProviderConnectionState, IMessagePeek, IHistoryWindowReader, IContactBackend, IFrequentContacts,
        IGroupBackend, IGroupManagement, IDirectChatLookup, IFirstMessageStarter, ISearchBackend, ISearchScopeInfo, IMediaReader, IAttachmentBackend,
        IAttachmentBatchBackend, IChatSnoozes
    {
        // Runs first in every catalogue method, with its wire name: where a test throws, delays or blocks.
        public Func<string, CancellationToken, Task> Enter = (_, _) => Task.CompletedTask;
        // Nullable answers come back null.
        public bool Miss;
        // How many conversations chats.list answers with (2 is the shape the conformance case compares).
        public int ListSize = 2;
        // Members that are not in the catalogue yet, by name, when something reached them.
        public readonly ConcurrentQueue<string> Direct = new();

        // Mutations: how often each wire method reached this object, and with what, then the same Enter hook as a read.
        public readonly ConcurrentDictionary<string, int> Calls = new();
        public readonly ConcurrentDictionary<string, string> Last = new();
        public int CallsOf(string method) => Calls.GetValueOrDefault(method);

        private Task E(string method, CancellationToken ct) => Enter(method, ct);
        private Task M(string method, string arguments, CancellationToken ct)
        {
            Calls.AddOrUpdate(method, 1, (_, count) => count + 1);
            Last[method] = arguments;
            return Enter(method, ct);
        }
        private void D(string member) => Direct.Enqueue(member);
        // The synchronous members: which of them reached this object. The proxies never ask it; a caller in the
        // server's process may.
        public readonly ConcurrentQueue<string> SyncReached = new();
        private T S<T>(string member, T value) { SyncReached.Enqueue(member); return value; }
        private static ChatSummary ChatOf(string id, string title = "chat") => ProtocolChecks.Chat(true) with { Id = id, Title = title };
        private static ChatMessage MessageOf(string chatId, string id) => ProtocolChecks.Message(true, id) with { ChatId = chatId };

        public async Task<BackendInfo> DiscoverAsync(CancellationToken ct = default) { await E(ProtocolMethods.BackendDiscover, ct); return new("Fake", "1.2.3", true); }
        public async Task<IReadOnlyList<ChatAccount>> GetAccountsAsync(CancellationToken ct = default) { await E(ProtocolMethods.AccountsList, ct); return [new("a-1", "sms", "Test Account", "connected", "bridge", "google")]; }

        public async Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken ct = default)
        { await E(ProtocolMethods.ChatsList, ct); return new(ListSize == 2 ? [ChatOf("chat-1", "list:" + olderThan), ProtocolChecks.Chat(false)] : [.. Enumerable.Range(0, ListSize).Select(i => ChatOf("chat-" + i, "row"))], olderThan is null, olderThan, "new"); }
        public async Task<ChatSummary> GetChatAsync(string chatId, CancellationToken ct = default) { await E(ProtocolMethods.ChatsGet, ct); return ChatOf(chatId); }
        public async Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken ct = default)
        { await E(ProtocolMethods.MessagesPage, ct); return new([MessageOf(chatId, olderThan ?? "first"), ProtocolChecks.Message(false, "m-2")], olderThan is null, olderThan, "new"); }

        public async Task<ChatSettings> GetSettingsAsync(string chatId, CancellationToken ct = default) { await E(ProtocolMethods.ChatsSettings, ct); return new(ChatOf(chatId, "settings"), true); }
        public async Task<ChatSummary> SetAsync(string chatId, ChatSetting setting, bool value, CancellationToken ct = default)
        { await M(ProtocolMethods.ChatsSet, $"{chatId}|{setting}|{value}", ct); return ChatOf(chatId, setting + ":" + value); }
        public async Task DeleteChatAsync(string chatId, CancellationToken ct = default) { await M(ProtocolMethods.ChatsDelete, chatId, ct); }

        public async Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken ct = default) { await E(ProtocolMethods.ChatsSendPermission, ct); return new(true, TestSentence.Of("send:" + chatId), 160, true, "caution"); }
        public async Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken ct = default)
        { await M(ProtocolMethods.MessagesSend, $"{chatId}|{text}", ct); return new SendReceipt(chatId, "pending:" + text, ["p-1"]); }
        public async Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken ct = default) { await E(ProtocolMethods.MessagesResolve, ct); return MessageOf(chatId, messageId); }

        public async Task<bool> CanMarkReadAsync(string chatId, CancellationToken ct = default) { await E(ProtocolMethods.ChatsCanMarkRead, ct); return chatId != "closed"; }
        // What MessagingRouter.MarkReadAsync does first: refuse a private-reading conversation's read that did not come
        // through the gate.
        public MessageLink.Presentation.Services.PrivateReading? Reading;
        public int Refused;
        public Task MarkReadAsync(string chatId, string messageId, CancellationToken ct = default)
        {
            if (MessageLink.Presentation.Services.PrivateReadingGate.Refuses(Reading, chatId, "read")) { Refused++; return Task.CompletedTask; }
            return M(ProtocolMethods.ChatsMarkRead, $"{chatId}|{messageId}", ct);
        }

        public bool HasLocalActionOptions => S("HasLocalActionOptions", true);
        public async Task<MessageActionOptions> GetOptionsAsync(string chatId, string messageId, CancellationToken ct = default)
        { await E(ProtocolMethods.MessagesActionOptions, ct); return new(true, ["react:" + messageId], [chatId], true, true, true, 4000); }
        public async Task<SendReceipt> ReplyAsync(string chatId, string messageId, string text, CancellationToken ct = default)
        { await M(ProtocolMethods.MessagesReply, $"{chatId}|{messageId}|{text}", ct); return new SendReceipt(chatId, "reply:" + messageId + ":" + text); }
        public async Task ReactAsync(string chatId, string messageId, string reaction, bool remove, CancellationToken ct = default)
        { await M(ProtocolMethods.MessagesReact, $"{chatId}|{messageId}|{reaction}|{remove}", ct); }
        public async Task EditAsync(string chatId, string messageId, string? originalText, string text, CancellationToken ct = default)
        { await M(ProtocolMethods.MessagesEdit, $"{chatId}|{messageId}|{originalText ?? "<null>"}|{text}", ct); }
        public async Task DeleteAsync(string chatId, string messageId, bool forEveryone, CancellationToken ct = default)
        { await M(ProtocolMethods.MessagesDelete, $"{chatId}|{messageId}|{forEveryone}", ct); }
        public Task LoadLinkPreviewsAsync(string chatId, IReadOnlyList<string> messageIds, CancellationToken ct = default) =>
            M(ProtocolMethods.MessagesLoadLinkPreviews, $"{chatId}|{string.Join(",", messageIds)}", ct);

        public bool AnyConnected => S("AnyConnected", true);
        public bool IsConnected(string chatId) => S("IsConnected", chatId != "offline");
        public bool IsScopeConnected(string scope) => S("IsScopeConnected", scope == "google-direct:");
        public bool IsConfigured(string scope) => S("IsConfigured", scope != "unconfigured:");
        public AccountHealth Health(string scope) => S("Health", scope == "instagram:" ? AccountHealth.WaitsOnSignIn(AccountHealthReasons.AccountCheck)
            : scope == "google-direct:" ? AccountHealth.Connected : AccountHealth.Reconnecting);

        public async ValueTask<ChatMessage?> PeekAsync(string chatId, string messageId, CancellationToken ct = default)
        { await E(ProtocolMethods.MessagesPeek, ct); return Miss ? null : MessageOf(chatId, "peek:" + messageId); }
        public async ValueTask<ChatMessage?> PeekWholeAsync(string chatId, string messageId, CancellationToken ct = default)
        { await E(ProtocolMethods.MessagesPeekWhole, ct); return Miss ? null : MessageOf(chatId, "whole:" + messageId); }
        public bool HoldsPartialCopies(string chatId) => S("HoldsPartialCopies", chatId.StartsWith("instagram:", StringComparison.Ordinal));

        public bool CanReadWindow(string chatId) => S("CanReadWindow", chatId != "no-window");
        // The fresher rows a window promises (HistoryWindow.Refreshed); none unless a test sets it.
        public Func<string, CancellationToken, Task<IReadOnlyList<ChatMessage>>>? Refresh;
        public async Task<HistoryWindow> ReadWindowAsync(string chatId, DateTimeOffset at, int older, int newer, CancellationToken ct = default)
        {
            await M(ProtocolMethods.HistoryWindow, $"{chatId}|{at:o}|{older}|{newer}", ct);
            var window = new HistoryWindow([MessageOf(chatId, "window")], true, false);
            return Refresh is { } make ? window with { Refreshed = make(chatId, ct) } : window;
        }
        public async Task<HeldHistory?> ReadHeldAsync(string chatId, DateTimeOffset after, int limit, CancellationToken ct = default)
        { await E(ProtocolMethods.HistoryHeld, ct); return Miss ? null : new HeldHistory([MessageOf(chatId, "held:" + limit)], after.Year > 2000); }

        public async Task<ContactOptions> GetContactOptionsAsync(string accountId, CancellationToken ct = default) { await E(ProtocolMethods.ContactsOptions, ct); return new(true, true, "options:" + accountId, true); }
        public async Task<IReadOnlyList<ContactPerson>> FindContactsAsync(string accountId, string query, CancellationToken ct = default)
        { await E(ProtocolMethods.ContactsFind, ct); return [ProtocolChecks.Person(true) with { AccountId = accountId, Name = query }, ProtocolChecks.Person(false)]; }
        public async Task<ChatSummary> StartDirectAsync(ContactPerson contact, bool allowInvite, CancellationToken ct = default)
        { await M(ProtocolMethods.ContactsStartDirect, $"{Json(contact)}|{allowInvite}", ct); return ChatOf("started:" + contact.Id); }
        public async Task<IReadOnlyList<ContactPerson>?> GetFrequentContactsAsync(string accountId, CancellationToken ct = default)
        { await E(ProtocolMethods.ContactsFrequent, ct); return Miss ? null : [ProtocolChecks.Person(true) with { AccountId = accountId }]; }

        public async Task<GroupOptions> GetGroupOptionsAsync(string accountId, CancellationToken ct = default) { await E(ProtocolMethods.GroupsOptions, ct); return new(true, TestSentence.Of("group:" + accountId), 2, 20, true, true, 1, 50); }
        public async Task<ChatSummary> CreateGroupAsync(string accountId, IReadOnlyList<ContactPerson> people, string title, CancellationToken ct = default)
        { await M(ProtocolMethods.GroupsCreate, $"{accountId}|{Json(people)}|{title}", ct); return ChatOf("group", title); }
        public int GroupNameMaximum => S("GroupNameMaximum", 77);
        public int AddMaximum => S("AddMaximum", 9);
        public bool IsMember(ChatSummary chat, ContactPerson person) => S("IsMember", person.Id == "member");
        public async Task<ChatSummary> RenameGroupAsync(string chatId, string title, CancellationToken ct = default)
        { await M(ProtocolMethods.GroupsRename, $"{chatId}|{title}", ct); return ChatOf(chatId, title); }
        public async Task<ChatSummary> AddGroupMembersAsync(string chatId, IReadOnlyList<ContactPerson> people, CancellationToken ct = default)
        { await M(ProtocolMethods.GroupsAddMembers, $"{chatId}|{Json(people)}", ct); return ChatOf(chatId, "added:" + people.Count); }
        public async Task<ChatSummary> RemoveGroupMemberAsync(string chatId, string personId, CancellationToken ct = default)
        { await M(ProtocolMethods.GroupsRemoveMember, $"{chatId}|{personId}", ct); return ChatOf(chatId, "removed:" + personId); }
        public ChatSummary? FindDirectChat(ContactPerson contact) => S("FindDirectChat", contact.Id == "known" ? ChatOf("direct") : null);
        public async Task<ChatSummary> StartDirectWithMessageAsync(ContactPerson contact, string text, CancellationToken ct = default)
        { await M(ProtocolMethods.ContactsStartWithMessage, $"{Json(contact)}|{text}", ct); return ChatOf("first:" + contact.Id, text); }
        public int MaxFirstMessageLength => S("MaxFirstMessageLength", 321);

        public string SearchScopeDescription => S("SearchScopeDescription", "fake scope");
        public async Task<Page<SearchHit>> SearchAsync(SearchRequest request, string? cursor = null, CancellationToken ct = default)
        { await E(ProtocolMethods.SearchQuery, ct); return new([new SearchHit(ChatOf("hit", request.Query), MessageOf("hit", cursor ?? "start")), new SearchHit(ProtocolChecks.Chat(false), null)], cursor is null, cursor, "n"); }

        public Task<byte[]> ReadImageAsync(MessageAttachment attachment, CancellationToken ct = default, bool inline = false) { D("ReadImageAsync"); return Task.FromResult(new byte[] { 1, 2, 3 }); }
        public async Task<SendPermission> GetPermissionAsync(string chatId, CancellationToken ct = default) { await E(ProtocolMethods.ChatsAttachmentPermission, ct); return new(true, TestSentence.Of("files:" + chatId), null, false, null); }
        public Task<SendPermission> GetFilePermissionAsync(string chatId, AttachmentFile file, CancellationToken ct = default) { D("GetFilePermissionAsync"); return Task.FromResult(new SendPermission(true, $"file")); }
        public Task<AttachmentCaptionSupport> GetCaptionSupportAsync(string chatId, AttachmentFile file, CancellationToken ct = default) { D("GetCaptionSupportAsync"); return Task.FromResult(new AttachmentCaptionSupport(true, 10)); }
        public Task<SendReceipt> SendAsync(string chatId, AttachmentFile file, CancellationToken ct = default, string? caption = null) { D("SendAsync"); return Task.FromResult(new SendReceipt(chatId, "file")); }
        public bool CanSave(MessageAttachment attachment) => S("CanSave", attachment.Id == "att-1");
        public Task CopyToAsync(MessageAttachment attachment, Stream destination, CancellationToken ct = default) { D("CopyToAsync"); return Task.CompletedTask; }
        public bool CanSendBatch(string chatId, IReadOnlyList<AttachmentFile> files) => S("CanSendBatch", files.Count > 1);
        public Task<SendReceipt> SendBatchAsync(string chatId, IReadOnlyList<AttachmentFile> files, CancellationToken ct = default) { D("SendBatchAsync"); return Task.FromResult(new SendReceipt(chatId, "batch")); }
        public bool DrawsPhotosAtOnce(string chatId, IReadOnlyList<AttachmentFile> files) => S("DrawsPhotosAtOnce", true);

        public async Task<DateTimeOffset?> GetAsync(string profile, string chatId, CancellationToken ct = default)
        { await E(ProtocolMethods.SnoozesGet, ct); return Miss ? null : new DateTimeOffset(2026, 10, 12, 8, profile.Length, 0, TimeSpan.FromHours(1)); }
        public async Task SetAsync(string profile, string chatId, DateTimeOffset? until, CancellationToken ct = default)
        { await M(ProtocolMethods.SnoozesSet, $"{profile}|{chatId}|{(until is { } at ? at.ToString("o") : "<null>")}", ct); }
        public async Task<IReadOnlyList<ChatSnooze>> ListAsync(CancellationToken ct = default)
        { await E(ProtocolMethods.SnoozesList, ct); return [new("profile", "chat-1", new DateTimeOffset(2026, 10, 12, 8, 0, 0, TimeSpan.Zero))]; }
    }

    // What the host would push for the fake's answers: Google connected (with a sign-in that only needs renewing),
    // Messenger and Instagram configured, the limits the fake states, and a typing service that can do both. The fake's
    // per-conversation answers are the server's own (history.canReadWindow, contacts.findDirect,
    // attachments.canSendBatch, search.scopeDescription).
    internal static ServerState FakeState() => new(
        [new ScopeState(ProviderScopes.Google, true, true, true, WindowReads: WindowReads.PerChat, CanSave: true, DrawsPhotosAtOnce: true),
         new ScopeState(ProviderScopes.Messenger, false, true, WindowReads: WindowReads.Always, CanSave: true),
         new ScopeState(ProviderScopes.Instagram, false, true, HoldsPartialCopies: true, Health: AccountHealthWords.WaitsOnSignIn, Reason: AccountHealthReasons.AccountCheck)],
        new MessengerAccountState(false, true, false, MessengerEncryption.Unknown), new InstagramAccountState(false, true, null, null),
        new GoogleMessagesAccountState(false, false, false, false, null, null, false), [], [],
        new ServerLimits(true, 321, 77, 9, 10), new TypingState(true, true), new AccountRevisions());

    // ---- A connection wired as the app wires it ----

    internal sealed class Wired : IDisposable
    {
        public Fake Fake { get; } = new();
        public LoopbackProtocol Protocol { get; }
        public ProtocolServices Direct { get; }
        public ProtocolServices Proxied { get; }
        public MessagingProxy Messaging { get; }
        public DirectoryProxy Directory { get; }
        public MediaProxy Media { get; }
        /// <summary>The client's copy of the server's state: what the fake would say for each scope, as the server's
        /// builder would have pushed it.</summary>
        public ServerStateCache State { get; } = new();
        public List<string> Log { get; } = [];
        /// <summary>The window's own client half (what <c>MESSAGELINK_PROTOCOL=local</c> and the loopback both hand the
        /// window), when asked for.</summary>
        public ProtocolSeams? Seams { get; }

        /// <summary>Every fixture made while this is set is built through the window's client half, which is how the
        /// pipe re-run holds the suites that use it to it too.</summary>
        public static bool ThroughSeamsByDefault;

        /// <param name="throughSeams"> The proxies are the ones the app's <see cref="ProtocolSeams.Over"/> builds from
        /// the client and the cache, instead of made one by one here, so whatever runs against this fixture (and the
        /// pipe re-run of it, <c>ProtocolRig</c>) holds the app's client half to the protocol. </param>
        public Wired(OperationJournal? journal = null, bool? throughSeams = null)
        {
            var seamed = throughSeams ?? ThroughSeamsByDefault;
            var f = Fake;
            // A server in this process wraps its router so that a request's admission reaches the router's own refusal
            // (PrivateReadingServerReadState).
            Direct = new ProtocolServices(f, f, f, f, f, f, f, f, f, f, new MessageLink.Presentation.Services.PrivateReadingServerReadState(f), f, f, f, f, f, f, f, AttachmentBatches: f);
            // The client half states itself to the server (client.state) as soon as it exists, so that server has
            // somewhere to put it.
            if (seamed) Direct = Direct with { ClientState = new MessageLink.Server.ServerClientState() };
            Protocol = ProtocolRig.Start(Direct, "0.0.0-test", line => { lock (Log) Log.Add(line); }, journal, State);
            State.Apply(FakeState());
            var client = Protocol.Client;
            if (seamed)
            {
                Seams = ProtocolSeams.Over(client, State, new ClientProtector(), new MessageLink.Presentation.Services.PrivateReading());
                // The port set's own proxies, under the types the fixture's callers read.
                var ports = Seams.Ports;
                Messaging = Seams.Messaging; Directory = (DirectoryProxy)ports.Contacts; Media = (MediaProxy)ports.MediaReader;
                Proxied = new ProtocolServices(ports.Accounts, Messaging, Messaging, Messaging, Messaging, Messaging, Directory, Directory, Directory,
                    ports.ArchiveSearch, Messaging, Messaging, Media, ports.Snoozes, Messaging, Messaging, Directory, Directory);
                return;
            }
            Messaging = new MessagingProxy(client, State);
            Directory = new DirectoryProxy(client, State);
            Media = new MediaProxy(client, State);
            Proxied = new ProtocolServices(new ChatBackendProxy(client), Messaging, Messaging, Messaging, Messaging, Messaging, Directory, Directory, Directory,
                new SearchProxy(client), Messaging, Messaging, Media, new SnoozeProxy(client), Messaging, Messaging, Directory, Directory);
        }

        public void Dispose()
        {
            Seams?.Dispose();
            Protocol.Dispose();
        }
    }

    /// <summary>Bytes in, the same bytes out: a protector for the files a client half keeps its memory in.</summary>
    internal sealed class ClientProtector : IStateProtector
    {
        public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult(value);
        public Task<byte[]> UnprotectAsync(byte[] value) => Task.FromResult(value);
    }

    // One call per catalogue method, written against the ports only, so the same line runs on the fake and on the
    // proxy.
    internal static readonly Dictionary<string, Func<ProtocolServices, Task<object?>>> Cases = new()
    {
        [ProtocolMethods.BackendDiscover] = async p => await p.Backend!.DiscoverAsync(),
        [ProtocolMethods.AccountsList] = async p => await p.Backend!.GetAccountsAsync(),
        [ProtocolMethods.ChatsList] = async p => await p.Chats!.GetChatsAsync("cursor-7"),
        [ProtocolMethods.ChatsGet] = async p => await p.Chats!.GetChatAsync("chat-42"),
        [ProtocolMethods.ChatsSettings] = async p => await p.Settings!.GetSettingsAsync("chat-43"),
        [ProtocolMethods.ChatsSendPermission] = async p => await p.Sender!.GetSendPermissionAsync("chat-44"),
        [ProtocolMethods.ChatsAttachmentPermission] = async p => await p.Attachments!.GetPermissionAsync("chat-45"),
        [ProtocolMethods.ChatsCanMarkRead] = async p => (object)await p.ReadState!.CanMarkReadAsync("chat-46"),
        [ProtocolMethods.MessagesPage] = async p => await p.Chats!.GetMessagesAsync("chat-47", "older-3"),
        [ProtocolMethods.MessagesResolve] = async p => await p.Sender!.ResolveMessageAsync("chat-48", "m-48"),
        [ProtocolMethods.MessagesPeek] = async p => await p.Peek!.PeekAsync("chat-49", "m-49"),
        [ProtocolMethods.MessagesPeekWhole] = async p => await p.Peek!.PeekWholeAsync("chat-50", "m-50"),
        [ProtocolMethods.MessagesActionOptions] = async p => await p.Actions!.GetOptionsAsync("chat-51", "m-51"),
        [ProtocolMethods.HistoryHeld] = async p => await p.History!.ReadHeldAsync("chat-52", new DateTimeOffset(2026, 10, 8, 9, 0, 0, TimeSpan.FromHours(-4)), 33),
        [ProtocolMethods.ContactsOptions] = async p => await p.Contacts!.GetContactOptionsAsync("account-53"),
        [ProtocolMethods.ContactsFind] = async p => await p.Contacts!.FindContactsAsync("account-54", "Query é 😀"),
        [ProtocolMethods.ContactsFrequent] = async p => await p.FrequentContacts!.GetFrequentContactsAsync("account-55"),
        [ProtocolMethods.GroupsOptions] = async p => await p.Groups!.GetGroupOptionsAsync("account-56"),
        [ProtocolMethods.SearchQuery] = async p => await p.Search!.SearchAsync(new SearchRequest("needle", SearchKind.Messages, "chat-57",
            new SearchFilters("Test", "sms", new DateOnly(2026, 1, 2), new DateOnly(2026, 2, 3), SearchContent.Photos, ["chat-1", "chat-2"])), "cursor-57"),
        [ProtocolMethods.SnoozesGet] = async p => await p.Snoozes!.GetAsync("profile-58", "chat-58"),
        [ProtocolMethods.SnoozesList] = async p => await p.Snoozes!.ListAsync(),
    };

    internal static string Json(object? value) => JsonSerializer.Serialize(value, ProtocolJson.Options);

    // ---- Conformance ----

    private static async Task ConformanceAsync()
    {
        // The reads; the mutations and ops.status have their own cases in ProtocolMutationChecks.
        Check(Cases.Keys.OrderBy(name => name, StringComparer.Ordinal).SequenceEqual(ProtocolMethods.Catalog.Where(entry => !entry.Mutation && entry.Name != ProtocolMethods.OpsStatus
                    && entry.Name != ProtocolMethods.ChatsSync // ConversationSyncChecks
                    && !entry.Name.StartsWith("phonebook.", StringComparison.Ordinal) // contacts through the phone (PhoneContactsChecks)
                    && entry.Name is not (ProtocolMethods.HistorySync or ProtocolMethods.HistoryOlder or ProtocolMethods.HistoryChanges or ProtocolMethods.HistoryFeed
                        or ProtocolMethods.HistoryVerify or ProtocolMethods.HistoryMirror) // WholeHistoryChecks
                    && entry.Name is not (ProtocolMethods.EventsSubscribe or ProtocolMethods.EventsUnsubscribe) // the feed has its own checks (ProtocolEventChecks)
                    && !ProtocolMediaChecks.Owns(entry.Name) // and so does media (ProtocolMediaChecks)
                    && !ProtocolAccountChecks.Owns(entry.Name) // and the account methods (ProtocolAccountChecks)
                    && !ProtocolReadingChecks.Owns(entry.Name) // and the reading methods (ProtocolReadingChecks)
                    && !ProtocolDiagnosticsChecks.Owns(entry.Name) // and host.diagnostics (ProtocolDiagnosticsChecks)
                    && !ProtocolKeptHistoryChecks.Owns(entry.Name) // and search.warmKept (ProtocolKeptHistoryChecks)
                    && !ProtocolIncomingChecks.Owns(entry.Name) // and the incoming-photo methods (ProtocolIncomingChecks)
                    && !ProtocolClientStateChecks.Owns(entry.Name) // and client.state (ProtocolClientStateChecks)
                    && !ProtocolShutdownChecks.Owns(entry.Name) // and host.shutdown (ProtocolShutdownChecks)
                    && !ProtocolNetworkChecks.Owns(entry.Name) // and the paired devices (ProtocolNetworkChecks)
                    && !ServerAdminChecks.Owns(entry.Name) // and the server's administration (ServerAdminChecks)
                    && !ServerLogChecks.Owns(entry.Name) // and the server's logs (ServerLogChecks)
                    && !PushChecks.Owns(entry.Name) // and the pushes to phones (PushChecks)
                    && !ServerBackupChecks.Owns(entry.Name) // and the server's own backup (ServerBackupChecks)
                    && !ProtocolSharedStateChecks.Owns(entry.Name)) // and the shared state (ProtocolSharedStateChecks)
                .Select(entry => entry.Name).OrderBy(name => name, StringComparer.Ordinal)),
            "a catalogue read method has no conformance case, or a case names a method that is not a catalogue read");
        Check(ProtocolDispatcher.Mismatches().Count == 0, string.Join("; ", ProtocolDispatcher.Mismatches()));
        Check(ProtocolDispatcher.Methods.Count == ProtocolMethods.All.Count);

        using var wired = new Wired();
        foreach (var (method, call) in Cases)
        {
            var expected = Json(await Within(call(wired.Direct)));
            var served = wired.Protocol.Served.Count(method);
            var actual = Json(await Within(call(wired.Proxied)));
            Check(expected == actual, method + " differs through the transport");
            Check(wired.Protocol.Served.Count(method) == served + 1, method + " did not cross the transport exactly once");
            Check(expected != "null" && expected.Length > 2, method + " produced no data to compare");
        }
        // The server writes a result straight into the frame; that must be the text the frame type would have written.
        foreach (var id in new[] { "r1", "a\"b\\c é 😀", "" + new string('x', 100) })
            foreach (var value in new object?[] { ProtocolChecks.Chat(true), ProtocolChecks.Message(true), null, true, new Page<string>(["é", "<&>"], false, null, null) })
            {
                var json = JsonSerializer.SerializeToUtf8Bytes(value, ProtocolJson.Options);
                Check(Frames.SerializeResult(id, json) == Frames.Serialize(new ResponseFrame(id, JsonSerializer.SerializeToElement(value, ProtocolJson.Options))), "SerializeResult differs from Serialize");
                Check(Frames.TryParse(Frames.SerializeResult(id, json), out var back, out _) && back is ResponseFrame response && response.Id == id && response.HasResult);
            }
        Console.WriteLine($"PASS All {Cases.Count} read methods give the same JSON direct and through proxy, loopback frames and dispatcher, and each crossed the wire once");

        // The same again through the window's own client half (ProtocolSeams.Over, which MESSAGELINK_PROTOCOL=local
        // gives the window with no backend of its own): the proxies it builds, from the client and the cache alone,
        // must answer exactly as the host's ports do. The pipe re-run of this suite (ProtocolPipeChecks) runs it again
        // with every connection a real pipe.
        using var seamed = new Wired(throughSeams: true);
        foreach (var (method, call) in Cases)
        {
            var expected = Json(await Within(call(seamed.Direct)));
            var served = seamed.Protocol.Served.Count(method);
            var actual = Json(await Within(call(seamed.Proxied)));
            Check(expected == actual, method + " differs through the window's client half");
            Check(seamed.Protocol.Served.Count(method) == served + 1, method + " did not cross the wire exactly once through the window's client half");
        }
        Check(seamed.Seams is { Link: null }, "the fixture did not build the window's client half");
        Console.WriteLine($"PASS All {Cases.Count} read methods give the same JSON through the window's client half (ProtocolSeams.Over) as direct, each crossing the wire once");
    }

    private static async Task NullAnswersAsync()
    {
        using var wired = new Wired { Fake = { Miss = true } };
        var nullable = new[] { ProtocolMethods.MessagesPeek, ProtocolMethods.MessagesPeekWhole, ProtocolMethods.HistoryHeld, ProtocolMethods.ContactsFrequent, ProtocolMethods.SnoozesGet };
        foreach (var method in nullable)
        {
            Check(await Within(Cases[method](wired.Direct)) is null, method + " direct");
            Check(await Within(Cases[method](wired.Proxied)) is null, method + " proxied");
            Check(wired.Protocol.Served.Count(method) == 1, method);
        }
        Console.WriteLine("PASS A null answer (a miss, no ranking, no snooze) comes back as null, not as an error or an empty value");
    }

    // ---- Errors ----

    private static async Task ErrorsAsync()
    {
        var failures = Enum.GetValues<BackendFailure>();
        var thrown = new List<Exception>();
        foreach (var failure in failures)
            foreach (var transient in new[] { false, true })
                thrown.Add(new BackendException(failure, TestSentence.Of("Safe words for " + failure)) { Transient = transient });
        thrown.Add(new SendException(false, $"Not sent."));
        thrown.Add(new SendException(true, $"May have been sent."));
        thrown.Add(new FirstMessageRequiredException($"Say something first."));
        thrown.Add(new NotSupportedException("secret-not-supported"));
        thrown.Add(new OperationCanceledException("secret-cancel"));
        thrown.Add(new InvalidOperationException("secret-detail C:\\Users\\someone\\AppData"));
        thrown.Add(new IOException("secret-io"));

        using var wired = new Wired();
        var seen = 0;
        foreach (var exception in thrown)
        {
            wired.Fake.Enter = (_, _) => Task.FromException(exception);
            foreach (var (method, call) in Cases)
            {
                if (method is ProtocolMethods.MessagesPeek or ProtocolMethods.MessagesPeekWhole) continue; // best effort, below
                var caught = await Catch(() => call(wired.Proxied));
                Check(caught is not null, method + " swallowed " + exception.GetType().Name);
                Same(exception, caught!, method);
                seen++;
            }
        }
        // A display-only peek treats a failed connection as a miss rather than an error, as the direct peek does.
        wired.Fake.Enter = (_, _) => Task.FromException(new BackendException(BackendFailure.Unavailable, $"Down."));
        Check(await Within(Cases[ProtocolMethods.MessagesPeek](wired.Proxied)) is null && await Within(Cases[ProtocolMethods.MessagesPeekWhole](wired.Proxied)) is null);
        Console.WriteLine($"PASS {seen} (method x exception) pairs re-throw what a direct call would: backend failures with their flags, send outcomes, first-message, not-supported and cancelled; anything else becomes a fixed InvalidResponse");

        // A host with no implementation of a port answers not_supported.
        using var empty = ProtocolRig.Start(new ProtocolServices(), "0.0.0-test");
        var chats = new MessagingProxy(empty.Client, new ServerStateCache());
        Check(await Catch(() => chats.GetChatAsync("c")) is NotSupportedException);
        Console.WriteLine("PASS A port the host does not have answers not_supported");
    }

    private static void Same(Exception thrown, Exception caught, string where)
    {
        switch (thrown)
        {
            case BackendException backend:
                Check(caught is BackendException b && b.Failure == backend.Failure && b.Transient == backend.Transient && b.Message == backend.Message, where + " BackendException");
                break;
            case SendException send:
                Check(caught is SendException s && s.OutcomeUnknown == send.OutcomeUnknown && s.Message == send.Message, where + " SendException");
                break;
            case FirstMessageRequiredException first:
                Check(caught is FirstMessageRequiredException f && f.Message == first.Message, where + " FirstMessageRequired");
                break;
            case NotSupportedException:
                Check(caught is NotSupportedException ns && !ns.Message.Contains("secret"), where + " NotSupported");
                break;
            case OperationCanceledException:
                Check(caught is OperationCanceledException oc && !oc.Message.Contains("secret"), where + " Cancelled");
                break;
            default:
                // The framework's own exception: nothing of it, not even its type, reaches the interface.
                Check(caught is BackendException { Failure: BackendFailure.InvalidResponse, Message: ProtocolClient.FailedSentence }, where + " internal");
                break;
        }
    }

    internal static async Task<Exception?> Catch(Func<Task> call)
    {
        try { await Within(call()); return null; }
        catch (TimeoutException) { throw; }
        catch (Exception ex) { return ex; }
    }

    // ---- Raw sessions ----

    internal sealed class Raw : IDisposable
    {
        private readonly IFrameChannel wire;
        public Fake Fake { get; }
        public List<string> Log { get; } = [];
        public ProtocolCallStats Stats { get; }

        public ProtocolDispatcher Dispatcher { get; }

        public Raw(Fake? fake = null, OperationJournal? journal = null)
        {
            Fake = fake ?? new Fake();
            var (client, server) = ProtocolRig.CreatePair();
            wire = client;
            Stats = new ProtocolCallStats("protocol served", line => { lock (Log) Log.Add(line); });
            // A bare dispatcher over the catalogue's fake: each method's round trip is checked alone.
            Dispatcher = new ProtocolDispatcher(server, new ProtocolServices(Fake, Fake, Fake, Fake, Fake, Fake, Fake, Fake, Fake, Fake, Fake, Fake, Fake, Fake, Fake, Fake, Fake, Fake), "9.9.9",
                Stats, line => { lock (Log) Log.Add(line); }, journal);
            _ = Dispatcher.Start();
        }

        public Task SendAsync(string text) => wire.SendAsync(text).AsTask();
        public Task SendAsync(Frame frame) => SendAsync(Frames.Serialize(frame));
        public async Task<Frame> NextAsync()
        {
            var text = await Within(wire.Incoming.ReadAsync().AsTask());
            Check(Frames.TryParse(text, out var frame, out _), "the host wrote a frame it cannot read back: " + text);
            return frame!;
        }
        public async Task<bool> SilentAsync(int milliseconds = 150)
        {
            await Task.Delay(milliseconds);
            return !wire.Incoming.TryPeek(out _);
        }
        public async Task HelloAsync() { await SendAsync(new HelloFrame(ProtocolVersion.Minimum, "1.0.0")); Check(await NextAsync() is HelloFrame { Error: null }); }
        public void Dispose() => wire.Close();
    }

    internal static async Task<ResponseFrame> AskAsync(Raw raw, string id, string method, string? parameters = null)
    {
        await raw.SendAsync(parameters is null ? $"{{\"t\":\"req\",\"id\":\"{id}\",\"method\":\"{method}\"}}" : $"{{\"t\":\"req\",\"id\":\"{id}\",\"method\":\"{method}\",\"params\":{parameters}}}");
        var frame = await raw.NextAsync();
        return frame as ResponseFrame ?? throw new Exception("expected a response, got " + frame.GetType().Name);
    }

    private static async Task HandshakeAsync()
    {
        // The server picks the version, names itself and says which app it is.
        using (var raw = new Raw())
        {
            await raw.SendAsync(new HelloFrame(ProtocolVersion.Minimum, "0.1.391", Client: "windows"));
            var hello = await raw.NextAsync() as HelloFrame;
            Check(hello is { Protocol: ProtocolVersion.Minimum, App: "9.9.9", Server: HelloFrame.ServerName, Error: null });
            lock (raw.Log) Check(raw.Log.Contains($"protocol hello version={ProtocolVersion.Minimum} app=0.1.391"));
        }
        // A client that speaks only a newer or an older version is refused, in a hello of its own: one of 24, before the
        // ordered feed, among them, which every client says as its update refusal.
        foreach (var (version, minimum) in new (int, int?)[] { (ProtocolVersion.WholeHistory, null), (ProtocolVersion.WholeHistory, 1), (ProtocolVersion.Current + 1, null), (0, null), (-1, null), (ProtocolVersion.Current + 3, ProtocolVersion.Current + 1), (int.MaxValue, int.MaxValue) })
        {
            using var raw = new Raw();
            await raw.SendAsync(new HelloFrame(version, "0.1.391", MinProtocol: minimum));
            var refusal = await raw.NextAsync() as HelloFrame;
            Check(refusal is { Error.Code: ProtocolErrorCodes.ProtocolUnsupported, Server: HelloFrame.ServerName, MinProtocol: ProtocolVersion.Minimum }, $"a client of {version} was taken");
            // A refused client is still not greeted: its requests are refused too.
            Check((await AskAsync(raw, "r1", ProtocolMethods.AccountsList)).Error?.Code == ProtocolErrorCodes.InvalidRequest);
        }
        // A client that reaches further than the server falls back to the highest version both speak.
        using (var raw = new Raw())
        {
            await raw.SendAsync(new HelloFrame(ProtocolVersion.Current + 1, "0.1.391", MinProtocol: 1));
            Check(await raw.NextAsync() is HelloFrame { Protocol: ProtocolVersion.Current, Error: null });
            Check((await AskAsync(raw, "r1", ProtocolMethods.AccountsList)).Error is null);
        }
        // A request before the hello is refused with invalid_request, answered under its own id, and nothing runs.
        using (var raw = new Raw())
        {
            var response = await AskAsync(raw, "early-1", ProtocolMethods.ChatsGet, "{\"chatId\":\"c\"}");
            Check(response is { Id: "early-1", Error.Code: ProtocolErrorCodes.InvalidRequest });
            Check(raw.Fake.Direct.IsEmpty);
        }
        // The client object refuses a host it cannot talk to, with the fixed sentence and no ProtocolException.
        // Bare dispatchers: the greeting's version range is the dispatcher's own.
        var (clientEnd, serverEnd) = ProtocolRig.CreatePair();
        _ = new ProtocolDispatcher(serverEnd, new ProtocolServices(), "9.9.9").Start();
        using var newer = new ProtocolClient(clientEnd, "1.0.0", protocol: ProtocolVersion.Current + 2, minProtocol: ProtocolVersion.Current + 1);
        var ex = await Catch(() => newer.ConnectAsync());
        Check(ex is BackendException { Failure: BackendFailure.InvalidResponse, Message: ProtocolClient.VersionSentence });
        Check(await Catch(() => newer.CallAsync<BackendInfo>(ProtocolMethods.BackendDiscover)) is BackendException { Failure: BackendFailure.InvalidResponse });
        // A server older than the oldest a client accepts (24, before the ordered feed) is refused the same way, with
        // nothing called on it, as the phone refuses one.
        var (oldClient, oldServer) = ProtocolRig.CreatePair();
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        _ = new ProtocolDispatcher(oldServer, new ProtocolServices(), "9.9.9") { HighestProtocol = ProtocolVersion.OldestServer - 1 }.Start();
        using var older = new ProtocolClient(oldClient, "1.0.0", log: lines.Enqueue);
        Check(await Catch(() => older.ConnectAsync()) is BackendException { Failure: BackendFailure.InvalidResponse, Message: ProtocolClient.VersionSentence }
            && older.Version is null && lines.Contains("protocol refused reason=version"), "a server of 24 was taken");
        Check(ProtocolVersion.OldestServer == 25, "the oldest server a client takes moved");
        // And one in range connects and learns the version the server chose.
        var (okClient, okServer) = ProtocolRig.CreatePair();
        _ = new ProtocolDispatcher(okServer, new ProtocolServices(), "9.9.9").Start();
        using var good = new ProtocolClient(okClient, "1.0.0");
        await Within(good.ConnectAsync());
        Check(good.Version == ProtocolVersion.Current);
        Console.WriteLine("PASS Hello: the host names itself and picks the highest common version, refuses a client it cannot match, and answers nothing before it is greeted");
    }

    private static async Task RequestRulesAsync()
    {
        using var raw = new Raw();
        await raw.HelloAsync();

        var unknown = await AskAsync(raw, "u1", "nothing.here");
        Check(unknown is { Id: "u1", Error: { Code: ProtocolErrorCodes.UnknownMethod } });
        Check(!unknown.Error!.Message.Text.Contains("nothing.here"), "the unknown method name is not echoed");

        foreach (var bad in new[] { "{}", "{\"chatId\":5}", "{\"chatId\":null}", "{\"chatId\":{\"a\":1}}", "{\"other\":\"x\"}" })
        {
            var response = await AskAsync(raw, "b1", ProtocolMethods.ChatsGet, bad);
            Check(response.Error?.Code == ProtocolErrorCodes.InvalidRequest, bad);
        }
        Check((await AskAsync(raw, "b2", ProtocolMethods.ChatsGet)).Error?.Code == ProtocolErrorCodes.InvalidRequest, "params left out of a method that needs them");
        Check((await AskAsync(raw, "b3", ProtocolMethods.SearchQuery, "{\"cursor\":\"x\"}")).Error?.Code == ProtocolErrorCodes.InvalidRequest, "a nested required record left out");
        Check((await AskAsync(raw, "b4", ProtocolMethods.SearchQuery, "{\"request\":{\"kind\":\"messages\"}}")).Error?.Code == ProtocolErrorCodes.InvalidRequest, "a required member of a nested record left out");
        Check((await AskAsync(raw, "b5", ProtocolMethods.SearchQuery, "{\"request\":{\"query\":\"q\",\"kind\":\"nonsense\"}}")).Error?.Code == ProtocolErrorCodes.InvalidRequest, "an enum value nobody knows");
        // The server ran none of them.
        Check(raw.Fake.Direct.IsEmpty);

        // Params that are all optional may be left out; params on a method that takes none are ignored; unknown members
        // are ignored.
        Check((await AskAsync(raw, "o1", ProtocolMethods.ChatsList)).Error is null);
        Check((await AskAsync(raw, "o2", ProtocolMethods.ChatsList, "{}")).Error is null);
        Check((await AskAsync(raw, "o3", ProtocolMethods.AccountsList, "{\"stray\":1}")).Error is null);
        var tolerant = await AskAsync(raw, "o4", ProtocolMethods.ChatsGet, "{\"chatId\":\"c-9\",\"future\":[1,2]}");
        Check(tolerant.Error is null && tolerant.ResultAs<ChatSummary>()!.Id == "c-9");

        // A frame that is not a request at all: answered if it names an id, otherwise dropped, and the connection
        // carries on.
        await raw.SendAsync("{\"t\":\"req\",\"id\":\"broken-1\"}");
        Check(await raw.NextAsync() is ResponseFrame { Id: "broken-1", Error.Code: ProtocolErrorCodes.InvalidRequest });
        await raw.SendAsync("not json at all secret-77");
        await raw.SendAsync("{\"t\":\"zzz\"}");
        Check(await raw.SilentAsync(), "a frame with no id has nobody to answer");
        Check((await AskAsync(raw, "after", ProtocolMethods.AccountsList)).Error is null);

        // A response or event from a client means nothing here.
        await raw.SendAsync(new ResponseFrame("x", default, new ProtocolError($"internal", $"m")));
        await raw.SendAsync(new EventFrame(1, "e", "chatChanged"));
        Check(await raw.SilentAsync());

        // A request id still in use is refused, and the first request still gets its one answer.
        var gate = new TaskCompletionSource();
        var entered = new TaskCompletionSource();
        raw.Fake.Enter = async (_, _) => { entered.TrySetResult(); await gate.Task; };
        await raw.SendAsync(new RequestFrame("dup", ProtocolMethods.AccountsList));
        await Within(entered.Task);
        await raw.SendAsync(new RequestFrame("dup", ProtocolMethods.AccountsList));
        Check(await raw.NextAsync() is ResponseFrame { Id: "dup", Error.Code: ProtocolErrorCodes.InvalidRequest });
        gate.SetResult();
        Check(await raw.NextAsync() is ResponseFrame { Id: "dup", Error: null });
        Check(await raw.SilentAsync());
        Console.WriteLine("PASS Unknown methods, bad or missing params, malformed frames and a reused request id are answered invalid_request or unknown_method without running anything");
    }

    // ---- Cancellation ----

    // Client -> server -> client, each hop recorded.
    internal sealed class Relay : IDisposable
    {
        public List<string> ToHost { get; } = [];
        public List<string> ToClient { get; } = [];
        public IFrameChannel Client { get; }
        private readonly IFrameChannel[] ends;

        public OperationJournal Journal { get; }

        public Relay(ProtocolServices services, OperationJournal? journal = null)
        {
            var (client, relayFacingClient) = ProtocolRig.CreatePair();
            var (relayFacingHost, host) = ProtocolRig.CreatePair();
            Client = client;
            ends = [relayFacingClient, relayFacingHost];
            _ = Pump(relayFacingClient, relayFacingHost, ToHost);
            _ = Pump(relayFacingHost, relayFacingClient, ToClient);
            Journal = journal ?? new OperationJournal();
            // A bare dispatcher behind a relay: the transport's ordering is what is checked.
            _ = new ProtocolDispatcher(host, services, "9.9.9", journal: Journal).Start();
        }

        /// <summary>The operation ids the server was sent, in order.</summary>
        public List<string> OperationIds()
        {
            lock (ToHost)
                return [.. ToHost.Select(frame =>
                {
                    using var document = JsonDocument.Parse(frame);
                    return document.RootElement.TryGetProperty("params", out var p) && p.TryGetProperty("clientOpId", out var id) ? id.GetString()! : "";
                }).Where(id => id.Length > 0)];
        }

        private static async Task Pump(IFrameChannel from, IFrameChannel to, List<string> record)
        {
            try
            {
                await foreach (var frame in from.Incoming.ReadAllAsync())
                {
                    lock (record) record.Add(frame);
                    await to.SendAsync(frame);
                }
            }
            catch (Exception) { }
            to.Close();
        }

        public int Count(List<string> record, string kind)
        {
            lock (record) return record.Count(frame => frame.Contains($"\"t\":\"{kind}\""));
        }

        public void Dispose() { foreach (var end in ends) end.Close(); }
    }

    internal static ProtocolServices All(Fake f) => new(f, f, f, f, f, f, f, f, f, f, f, f, f, f, f, f, f, f);

    private static async Task CancellationAsync()
    {
        var fake = new Fake();
        using var relay = new Relay(All(fake));
        using var client = new ProtocolClient(relay.Client, "0.0.0-test");

        // A slow call that honours its token: cancelling it from the client ends it with one answer, cancelled.
        var entered = new TaskCompletionSource();
        var hostSawCancel = new TaskCompletionSource();
        fake.Enter = async (_, ct) =>
        {
            entered.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { hostSawCancel.TrySetResult(); throw; }
        };
        using var source = new CancellationTokenSource();
        var call = client.CallAsync<ChatIdParams, ChatSummary>(ProtocolMethods.ChatsGet, new("chat-1"), source.Token);
        await Within(entered.Task);
        Check(!call.IsCompleted);
        source.Cancel();
        await Within(hostSawCancel.Task);
        var ex = await Catch(async () => await call);
        Check(ex is OperationCanceledException, "a cancelled call ends in OperationCanceledException");
        // Fixed: a second cancel that should not be sent has no event to wait for, only time for it to arrive.
        await Task.Delay(100);
        Check(relay.Count(relay.ToHost, "cancel") == 1);
        Check(relay.Count(relay.ToClient, "res") == 1, "exactly one res for the cancelled request");
        Console.WriteLine("PASS A call cancelled from the client sends one cancel, the host stops it, and the client sees OperationCanceledException from the single res");

        // A backend that ignores its token still answers, and the answer is the result: finished means its result.
        var release = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        fake.Enter = async (_, _) => { started.TrySetResult(); await release.Task; };
        using var second = new CancellationTokenSource();
        var stubborn = client.CallAsync<ChatIdParams, ChatSummary>(ProtocolMethods.ChatsGet, new("chat-2"), second.Token);
        await Within(started.Task);
        second.Cancel();
        await Until(() => relay.Count(relay.ToHost, "cancel") >= 2, "the second cancel reaching the host");
        // Fixed: the call has to stay cancelled-but-running for a moment before it is released; nothing signals that moment.
        await Task.Delay(50);
        release.SetResult();
        var result = await Within(stubborn);
        Check(result.Id == "chat-2", "the result is returned although the call was cancelled");
        Check(relay.Count(relay.ToClient, "res") == 2);
        Console.WriteLine("PASS A call whose backend ignores the cancel still gets its result, in its one res");

        // A token that is already cancelled never reaches the server.
        fake.Enter = (_, _) => Task.CompletedTask;
        var before = relay.Count(relay.ToHost, "req");
        using var done = new CancellationTokenSource();
        done.Cancel();
        Check(await Catch(async () => await client.CallAsync<ChatIdParams, ChatSummary>(ProtocolMethods.ChatsGet, new("chat-3"), done.Token)) is OperationCanceledException);
        Check(relay.Count(relay.ToHost, "req") == before);
        Console.WriteLine("PASS A token cancelled before the call sends nothing");
    }

    private static async Task LateCancelAsync()
    {
        var fake = new Fake();
        using var relay = new Relay(All(fake));
        using var client = new ProtocolClient(relay.Client, "0.0.0-test");
        using var source = new CancellationTokenSource();
        var result = await Within(client.CallAsync<ChatIdParams, ChatSummary>(ProtocolMethods.ChatsGet, new("chat-1"), source.Token));
        source.Cancel();
        // Fixed: a cancel that should not be sent has no event to wait for, only time for it to arrive.
        await Task.Delay(100);
        Check(result.Id == "chat-1" && relay.Count(relay.ToHost, "cancel") == 0 && relay.Count(relay.ToClient, "res") == 1);

        // A cancel frame for a request that has finished, sent by hand, changes nothing and draws no second answer.
        using var raw = new Raw();
        await raw.HelloAsync();
        var response = await AskAsync(raw, "done-1", ProtocolMethods.ChatsGet, "{\"chatId\":\"chat-9\"}");
        Check(response.Error is null && response.ResultAs<ChatSummary>()!.Id == "chat-9");
        await raw.SendAsync(new CancelFrame("done-1"));
        await raw.SendAsync(new CancelFrame("never-sent"));
        Check(await raw.SilentAsync(), "a late cancel draws no frame");
        Check((await AskAsync(raw, "done-2", ProtocolMethods.ChatsGet, "{\"chatId\":\"chat-8\"}")).Error is null);
        Console.WriteLine("PASS A cancel that arrives after the answer, or for no request, changes nothing");
    }

    // ---- Concurrency ----

    private static async Task ConcurrencyAsync()
    {
        using var wired = new Wired();
        // Two slow calls on the same method are inside the backend at the same moment: each waits for the other to
        // arrive, so a server that ran them one after the other would time out here.
        var arrived = 0;
        var both = new TaskCompletionSource();
        wired.Fake.Enter = async (_, _) =>
        {
            if (Interlocked.Increment(ref arrived) == 2) both.SetResult();
            await Within(both.Task);
        };
        var clock = Stopwatch.StartNew();
        var results = await Within(Task.WhenAll(wired.Messaging.GetChatAsync("a"), wired.Messaging.GetChatAsync("b")));
        Check(results[0].Id == "a" && results[1].Id == "b", "each caller gets its own answer");
        var overlapped = clock.Elapsed;

        // A call held in the backend does not hold up a different one behind it.
        var hold = new TaskCompletionSource();
        var inside = new TaskCompletionSource();
        wired.Fake.Enter = async (method, _) =>
        {
            if (method != ProtocolMethods.ChatsGet) return;
            inside.TrySetResult();
            await hold.Task;
        };
        var slow = wired.Messaging.GetChatAsync("slow");
        await Within(inside.Task);
        var quick = await Within(wired.Messaging.GetSendPermissionAsync("quick"));
        Check(quick.Reason == "send:quick" && !slow.IsCompleted, "a slow phone read must not block others");
        hold.SetResult();
        Check((await Within(slow)).Id == "slow");

        // Many at once, all answered with their own data.
        wired.Fake.Enter = (_, _) => Task.CompletedTask;
        var many = await Within(Task.WhenAll(Enumerable.Range(0, 200).Select(async i => (await wired.Messaging.GetChatAsync("c" + i)).Id == "c" + i)));
        Check(many.All(ok => ok));
        Console.WriteLine($"PASS Calls overlap in the backend ({overlapped.TotalMilliseconds:0} ms for two that wait for each other), a slow one blocks no other, and 200 at once each get their own answer");
    }

    private static async Task ClosedConnectionAsync()
    {
        using var wired = new Wired();
        var entered = new TaskCompletionSource();
        var hostSawCancel = new TaskCompletionSource();
        wired.Fake.Enter = async (_, ct) =>
        {
            entered.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { hostSawCancel.TrySetResult(); throw; }
        };
        var outstanding = wired.Messaging.GetChatAsync("chat-1");
        await Within(entered.Task);
        wired.Protocol.Client.Close();
        var ex = await Catch(async () => await outstanding);
        Check(ex is BackendException { Failure: BackendFailure.Unavailable, Message: ProtocolClient.LostSentence }, "an outstanding call fails as unavailable");
        await Within(hostSawCancel.Task);
        await Within(wired.Protocol.Serving);
        Check(await Catch(async () => await wired.Messaging.GetChatAsync("again")) is BackendException { Failure: BackendFailure.Unavailable });
        Check(await Catch(async () => await wired.Proxied.Backend!.DiscoverAsync()) is BackendException { Failure: BackendFailure.Unavailable });
        // A display-only peek is a miss, not an error, when the connection is gone.
        Check(await Within(wired.Messaging.PeekAsync("chat-1", "m-1").AsTask()) is null);
        Console.WriteLine("PASS A closed connection fails outstanding and later calls as unavailable, stops the host's work and leaves peeks as misses");
    }

    // ---- Capabilities ----

    private static async Task CapabilitiesAsync()
    {
        using var wired = new Wired();
        // The casts the window makes on a port object: each succeeds on the proxy, which answers from the host's state,
        // not from an object of its own.
        IMessageSender sender = wired.Messaging;
        Check(sender is IProviderConnectionState && sender is IMessagePeek && sender is ILinkPreviewLoader && sender is IHistoryWindowReader && sender is IMessageActions
            && sender is IMessageMutations && sender is IReadStateWriter && sender is IAdmittedReadStateWriter && sender is IChatSettingsBackend && sender is IChatDeletion && sender is IChatReader);
        var state = (IProviderConnectionState)sender;
        Check(state.IsScopeConnected("google-direct:") && !state.IsScopeConnected("messenger:") && !state.IsScopeConnected("nothing:"));
        Check(state.IsConfigured("messenger:") && state.IsConfigured("instagram:") && state.Health("instagram:").Reason == AccountHealthReasons.AccountCheck && !state.Health("messenger:").WaitsOnUser);
        Check(state.AnyConnected && state.IsConnected("google-direct:x") && !state.IsConnected("messenger:x"));
        var peek = (IMessagePeek)sender;
        Check(peek.HoldsPartialCopies("instagram:1") && !peek.HoldsPartialCopies("messenger:1"));
        Check(((IMessageActions)sender).HasLocalActionOptions);
        var windows = (IHistoryWindowReader)sender;
        Check(windows.CanReadWindow("messenger:1") && !windows.CanReadWindow("instagram:1"));
        // Google's is the server's answer for that conversation: no until it has been asked, then its.
        _ = windows.CanReadWindow("a");
        await Until(() => windows.CanReadWindow("a"), "the host's answer for a readable conversation");
        Check(!windows.CanReadWindow("no-window"));
        // Fixed: a lookup that should not change has no event to wait for, only time for a wrong answer to arrive.
        await Task.Delay(200);
        Check(!windows.CanReadWindow("no-window") && windows.CanReadWindow("a"));

        IContactBackend contacts = wired.Directory;
        Check(contacts is IDirectChatLookup && contacts is IFirstMessageStarter && contacts is IFrequentContacts && contacts is IGroupManagement && contacts is IGroupBackend);
        Check(((IFirstMessageStarter)contacts).MaxFirstMessageLength == 321);
        var groups = (IGroupManagement)contacts;
        Check(groups.GroupNameMaximum == 77 && groups.AddMaximum == 9);
        Check(groups.IsMember(ProtocolChecks.Chat(true), ProtocolChecks.Person(true)) == MessengerGroupMembership.IsMember(ProtocolChecks.Chat(true), ProtocolChecks.Person(true)));

        IAttachmentBackend media = wired.Media;
        Check(media is IAttachmentBatchBackend && media is IMediaReader);
        var file = new AttachmentFile("f", "text/plain", 1, _ => Task.FromResult<Stream>(new MemoryStream()));
        var batch = (IAttachmentBatchBackend)media;
        // The window asks the async form; the synchronous one reads that answer for the same files, and says no before
        // it.
        Check(!batch.CanSendBatch("c", [file, file]));
        Check(await Within(batch.CanSendBatchAsync("c", [file, file])) && !await Within(batch.CanSendBatchAsync("c", [file])));
        Check(batch.CanSendBatch("c", [file, file]) && !batch.CanSendBatch("c", [file]) && !batch.CanSendBatch("other", [file, file]), "the synchronous form reads the answer for the same conversation and files");
        Check(batch.DrawsPhotosAtOnce("google-direct:c", [new AttachmentFile("p", "image/jpeg", 1, file.OpenRead), new AttachmentFile("q", "image/jpeg", 1, file.OpenRead)]));
        Check(media.CanSave(new MessageAttachment(null, "file", null, null, false, false, false, Id: "google-media:1")) && !media.CanSave(ProtocolChecks.Message(true).Attachments[0]));

        ISearchBackend search = wired.Proxied.Search!;
        Check(search is ISearchScopeInfo);
        await Until(() => ((ISearchScopeInfo)search).SearchScopeDescription == "fake scope", "the host's words for the search scope");

        // A server whose search does not describe itself reads as MergedSearchBackend expects of one that does not.
        using var plain = ProtocolRig.Start(new ProtocolServices(Search: new Plain()), "0.0.0-test");
        var described = new SearchProxy(plain.Client, TimeSpan.FromMilliseconds(20));
        _ = described.SearchScopeDescription;
        // Fixed: the proxy asks on its own 20 ms timer, and a description that stays unchanged has no event to wait for.
        await Task.Delay(150);
        Check(described.SearchScopeDescription == "Searches each service's messages.", "a source that does not describe itself reads as MergedSearchBackend expects");

        // Every port interface a real router implements, the proxy implements too: a cast on the router's port must not
        // start failing.
        static string[] Ports(Type type) => type.GetInterfaces().Where(i => i.Namespace is "MessageLink.Core.Services" or "MessageLink.Core.Backend").Select(i => i.Name).Order().ToArray();
        // The composer's sink is not typing on the client: it is its own port with its own throttle
        // (ComposerActivityProxy), and nothing casts a typing port to it.
        static string[] WithoutAdmission(string[] ports) => [.. ports.Where(name => !name.StartsWith("IAdmitted", StringComparison.Ordinal) && name != "IComposerActivitySink")];
        Check(Ports(typeof(MessagingRouter)).SequenceEqual(WithoutAdmission(Ports(typeof(MessagingProxy)))), "MessagingRouter's interfaces: " + string.Join(",", Ports(typeof(MessagingRouter))));
        Check(Ports(typeof(DirectoryRouter)).SequenceEqual(Ports(typeof(DirectoryProxy))), "DirectoryRouter's interfaces: " + string.Join(",", Ports(typeof(DirectoryRouter))));
        // Warming the cache is its own port with its own proxy (MediaPrepareProxy), which nothing casts a media reader
        // to.
        Check(Ports(typeof(MediaRouter)).Where(name => name != "IMediaPreparer").SequenceEqual(Ports(typeof(MediaProxy))), "MediaRouter's interfaces: " + string.Join(",", Ports(typeof(MediaRouter))));
        Check(WithoutAdmission(Ports(typeof(TypingRouter))).SequenceEqual(WithoutAdmission(Ports(typeof(TypingProxy)))), "TypingRouter's interfaces: " + string.Join(",", Ports(typeof(TypingRouter))));
        Console.WriteLine("PASS Every optional interface the routers implement is implemented by their proxies, and their synchronous members answer from the host's state or from copies of its answers");
    }

    private sealed class Plain : ISearchBackend
    {
        public Task<Page<SearchHit>> SearchAsync(SearchRequest request, string? cursor = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    // ---- Measurement ----

    private sealed class ManualTime : TimeProvider
    {
        public long Ticks;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Ticks;
    }

    private static async Task MeasurementLinesAsync()
    {
        var written = new List<string>();
        var time = new ManualTime();
        var stats = new ProtocolCallStats("protocol calls", written.Add, time);
        stats.Record("chats.get", TimeSpan.FromMilliseconds(2));
        stats.Record("chats.get", TimeSpan.FromMilliseconds(4));
        stats.Record("accounts.list", TimeSpan.FromMilliseconds(1));
        Check(written.Count == 0, "nothing is written before a minute has passed");
        time.Ticks = 59_000;
        stats.Record("chats.get", TimeSpan.FromMilliseconds(6));
        Check(written.Count == 0);
        time.Ticks = 61_000;
        stats.Record("chats.get", TimeSpan.FromMilliseconds(6));
        Check(written.SequenceEqual(["protocol calls method=accounts.list n=1 avg_ms=1.00 worst_ms=1.00", "protocol calls method=chats.get n=4 avg_ms=4.50 worst_ms=6.00"]), string.Join(" | ", written));
        written.Clear();
        time.Ticks = 62_000;
        stats.Record("chats.get", TimeSpan.FromMilliseconds(1));
        Check(written.Count == 0, "at most once a minute");
        stats.Flush();
        Check(written.Count == 1 && stats.Count("chats.get") == 5);

        // Through the real thing: fixed words only, and only methods the catalogue names.
        using var wired = new Wired(throughSeams: false);
        await Within(wired.Messaging.GetChatAsync("messenger:secret-chat-id-123"));
        await Within(wired.Messaging.GetMessagesAsync("messenger:secret-chat-id-123"));
        wired.Protocol.Calls.Flush();
        wired.Protocol.Served.Flush();
        List<string> lines;
        lock (wired.Log) lines = [.. wired.Log];
        // A server keeping no whole history answers history.sync once as not supported; the reads after it go to
        // messages.page instead (ThreadCopies).
        Check(lines.Count(l => l.StartsWith("protocol calls ", StringComparison.Ordinal)) == 3 && lines.Count(l => l.StartsWith("protocol served ", StringComparison.Ordinal)) == 3
            && lines.Any(l => l.StartsWith("protocol calls method=history.sync n=1 ", StringComparison.Ordinal)), string.Join(" | ", lines));
        foreach (var line in lines)
        {
            Check(Regex.IsMatch(line, $@"^(protocol connected version={ProtocolVersion.Current}|protocol hello version={ProtocolVersion.Current} app=0\.0\.0-test|protocol (calls|served) method=[a-zA-Z.]+ n=\d+ avg_ms=\d+\.\d\d worst_ms=\d+\.\d\d)$"), line);
            Check(!line.Contains("secret"), line);
        }
        Check(lines.Contains($"protocol connected version={ProtocolVersion.Current}") && lines.Contains($"protocol hello version={ProtocolVersion.Current} app=0.0.0-test"));
        // A method name nobody offers is never written.
        using var raw = new Raw();
        await raw.HelloAsync();
        Check((await AskAsync(raw, "x", "secret.method")).Error?.Code == ProtocolErrorCodes.UnknownMethod);
        Check((await AskAsync(raw, "y", ProtocolMethods.AccountsList)).Error is null);
        raw.Stats.Flush();
        lock (raw.Log) Check(raw.Log.Any(l => l.StartsWith("protocol served method=accounts.list ", StringComparison.Ordinal)) && !raw.Log.Any(l => l.Contains("secret")));
        Console.WriteLine("PASS Call measurements are one fixed-format line per method at most once a minute, with no content");
    }

    private static async Task LatencyAsync()
    {
        using var wired = new Wired(throughSeams: false);
        var chat = wired.Messaging;
        for (var i = 0; i < 100; i++) await Within(chat.GetChatAsync("warm"));
        const int calls = 1000;
        var clock = Stopwatch.StartNew();
        for (var i = 0; i < calls; i++) await Within(chat.GetChatAsync("chat-" + i));
        var micros = clock.Elapsed.TotalMilliseconds * 1000 / calls;
        // The fake answers at once, so this is the transport: serialize, parse, route, serialize, parse, deserialize.
        Check(micros < 2000, $"{micros:0} us per chats.get");
        Check(wired.Protocol.Calls.Count(ProtocolMethods.ChatsGet) == calls + 100);
        // The same trip with next to nothing in it: what the transport costs before any data moves.
        var state = (IReadStateWriter)wired.Messaging;
        clock.Restart();
        for (var i = 0; i < calls; i++) await Within(state.CanMarkReadAsync("chat-1"));
        var tiny = clock.Elapsed.TotalMilliseconds * 1000 / calls;
        Console.WriteLine($"PASS {calls} sequential chats.get calls through the loopback transport take {micros:0} us each on average (a fully populated ChatSummary both ways; {tiny:0} us when the answer is a bool)");

        // A whole page of fully populated conversations, which is what a list refresh moves: reported, with a loose
        // bound.
        wired.Fake.ListSize = 200;
        const int pages = 20;
        clock.Restart();
        for (var i = 0; i < pages; i++) await Within(wired.Fake.GetChatsAsync());
        var direct = clock.Elapsed.TotalMilliseconds / pages;
        clock.Restart();
        for (var i = 0; i < pages; i++) await Within(wired.Messaging.GetChatsAsync());
        var over = clock.Elapsed.TotalMilliseconds / pages;
        Check(over < 250, $"{over:0.0} ms for a page of 200");
        Console.WriteLine($"PASS A page of 200 fully populated conversations costs {over:0.0} ms through the loopback transport against {direct:0.0} ms direct");
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ProtocolTransportChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
