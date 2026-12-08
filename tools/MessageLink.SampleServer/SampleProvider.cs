using System.Threading.Channels;
using MessageLink.App.Services.Hermes;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.SampleServer;

/// <summary>
/// The four providers in one, over <see cref="SampleWorld"/>: the Core ports a host serves, answered from memory. The people on the other side
/// behave a little: a text sent to one of them is delivered, then read (where the route reports reading), and a one-to-one conversation answers
/// with a short reply, so a client sees its own message walk through its states and a new message arrive. Nothing here reaches a service.
/// </summary>
internal sealed partial class SampleProvider(SampleWorld world, SampleProvider.Pace? pace = null) :
    IChatBackend, IChatReader, IMessageSender, IAdmittedReadStateWriter, IChatSettingsBackend, IMessageActions, IMediaReader, IRealtimeFeed, IAttachmentBackend, IAttachmentBatchBackend, IMessageMutations, IChatDeletion
{
    /// <summary>
    /// How long the other side takes: to receive a message, to read it, and to answer. The harness shortens them. <paramref name="List"/> is how long
    /// a page of the conversation list waits first: nothing by default, and a real server's 3.6 s on Google Messages to time how the
    /// phone opens against it (--list-wait). <paramref name="Send"/> is how long a send waits before it is taken (--send-wait): nothing by default,
    /// and a second or more to time how the phone feels while a Messenger helper uploads. <paramref name="MissingAlbumCopy"/> withholds that zero-based
    /// photo's copy while naming it in the receipt, to check an album whose echoes never all arrive; -1 withholds none.
    /// </summary>
    internal sealed record Pace(TimeSpan Delivered, TimeSpan Read, TimeSpan Reply, TimeSpan List = default, TimeSpan Send = default, int MissingAlbumCopy = -1, bool RefuseSends = false)
    {
        public static Pace Human { get; } = new(TimeSpan.FromSeconds(1.2), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(6));
    }

    public const int PageSize = 50;

    private readonly Pace timing = pace ?? Pace.Human;
    private readonly Channel<RealtimeEvent> events = Channel.CreateUnbounded<RealtimeEvent>();
    private int sends;

    private static readonly string[] Answers =
    [
        "Sounds good!", "Ha, yes 😄", "On my way", "Perfect, thanks", "Let me check and get back to you", "👍", "Love that", "Talk soon",
    ];

    public Task<BackendInfo> DiscoverAsync(CancellationToken cancellationToken = default) => Task.FromResult(new BackendInfo("Message Link sample", "1", true));

    // Google Messages' account alone, as the real server answers (accounts.list is Google's port there): a client finds the other three in
    // the identity's scopes, and a sample that listed all four hid a phone that looked nowhere else (New chat searched Google only).
    public Task<IReadOnlyList<ChatAccount>> GetAccountsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ChatAccount>>(
    [
        new(SampleWorld.GoogleAccount, SampleWorld.GoogleNetwork, "Pixel (sample)", "connected", "google-messages", "google-messages"),
        .. world.AddedAccounts,
    ]);

    public async Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default)
    {
        if (timing.List > TimeSpan.Zero) await Task.Delay(timing.List, cancellationToken).ConfigureAwait(false);
        // One page holds every conversation: there are few, and a cursor would only be one more thing to get wrong. A grown sample (--scale) comes
        // [ListPageSize] at a time, as a server's list does, its cursor where the next page starts.
        var all = world.Summaries();
        if (Hermes is { } hermes)
            all = [.. all.Concat((await hermes.GetChatsAsync(null, cancellationToken).ConfigureAwait(false)).Items).OrderByDescending(chat => chat.LastActivity ?? DateTimeOffset.MinValue)];
        if (all.Count <= ListPageSize) return olderThan is null ? new Page<ChatSummary>(all, false, null, null) : new Page<ChatSummary>([], false, null, null);
        var start = olderThan is null ? 0 : olderThan.StartsWith(ListCursor, StringComparison.Ordinal)
            && int.TryParse(olderThan.AsSpan(ListCursor.Length), System.Globalization.CultureInfo.InvariantCulture, out var at) ? Math.Clamp(at, 0, all.Count) : all.Count;
        var items = all.Skip(start).Take(ListPageSize).ToArray();
        var more = start + items.Length < all.Count;
        return new Page<ChatSummary>(items, more, more ? ListCursor + (start + items.Length).ToString(System.Globalization.CultureInfo.InvariantCulture) : null, null);
    }

    /// <summary>The most conversations one page of a grown sample's list holds.</summary>
    public const int ListPageSize = 50;
    private const string ListCursor = "sample-list:";

    public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Herm(chatId) ? H.GetChatAsync(chatId, cancellationToken) : Task.FromResult(Chat(chatId));

    public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
    {
        if (Herm(chatId)) return H.GetMessagesAsync(chatId, olderThan, cancellationToken);
        var (items, more) = world.Messages(chatId, olderThan, PageSize) ?? throw Missing();
        return Task.FromResult(new Page<ChatMessage>(items, more, more && items.Count > 0 ? items[0].SortKey : null, items.Count > 0 ? items[^1].SortKey : null));
    }

    public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default)
    {
        if (Herm(chatId)) return H.GetSendPermissionAsync(chatId, cancellationToken);
        var chat = Chat(chatId);
        return Task.FromResult(new SendPermission(true, $"", chat.Capabilities.MaxTextLength));
    }

    public async Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default)
    {
        if (Herm(chatId)) return await H.SendTextAsync(chatId, text, cancellationToken).ConfigureAwait(false);
        await TakingAsync(cancellationToken).ConfigureAwait(false);
        if (timing.RefuseSends) throw new SendException(false, $"The sample refuses this send.");
        return Send(chatId, text, null);
    }

    private Task TakingAsync(CancellationToken cancellationToken) => timing.Send > TimeSpan.Zero ? Task.Delay(timing.Send, cancellationToken) : Task.CompletedTask;

    public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => Herm(chatId) ? H.ResolveMessageAsync(chatId, messageId, cancellationToken) :
        Task.FromResult(world.Message(chatId, messageId) ?? throw new BackendException(BackendFailure.Unavailable, $"That message isn't in the sample."));

    public Task<bool> CanMarkReadAsync(string chatId, CancellationToken cancellationToken = default) => Herm(chatId) ? H.CanMarkReadAsync(chatId, cancellationToken) : Task.FromResult(world.Find(chatId) is not null);

    public Task MarkReadAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => MarkReadAsync(chatId, messageId, false, cancellationToken);

    public Task MarkReadAsync(string chatId, string messageId, bool admitted, CancellationToken cancellationToken = default)
    {
        if (Herm(chatId)) return H.MarkReadAsync(chatId, messageId, cancellationToken);
        if (!world.Change(chatId, chat => { chat.Unread = 0; chat.MarkedUnread = false; })) throw Missing();
        Raise(new RealtimeEvent(RealtimeKind.ChatChanged, chatId, [chatId]));
        return Task.CompletedTask;
    }

    public async Task<ChatSettings> GetSettingsAsync(string chatId, CancellationToken cancellationToken = default) =>
        Herm(chatId) ? new ChatSettings(await H.GetChatAsync(chatId, cancellationToken).ConfigureAwait(false), false) : new ChatSettings(Chat(chatId), true);

    public Task<ChatSummary> SetAsync(string chatId, ChatSetting setting, bool value, CancellationToken cancellationToken = default)
    {
        if (Herm(chatId)) throw Refused($"change this conversation's settings");
        var changed = world.Change(chatId, chat =>
        {
            switch (setting)
            {
                case ChatSetting.Archived: chat.Archived = value; break;
                case ChatSetting.Pinned: chat.Pinned = value; break;
                case ChatSetting.Muted: chat.Muted = value; break;
                case ChatSetting.MarkedUnread: chat.MarkedUnread = value; break;
                case ChatSetting.Spam: chat.Spam = value; break;
            }
        });
        if (!changed) throw Missing();
        Raise(new RealtimeEvent(RealtimeKind.ChatChanged, chatId, [chatId]));
        return Task.FromResult(Chat(chatId));
    }

    public Task<MessageActionOptions> GetOptionsAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
    {
        if (Herm(chatId)) return Task.FromResult(new MessageActionOptions(false, [], []));
        var message = world.Message(chatId, messageId) ?? throw Missing();
        var chat = world.Find(chatId)!;
        var self = Self(chat);
        var mine = message.Reactions.Where(r => r.ParticipantId == self).Select(r => r.Key).ToArray();
        var voice = chat.Network == GoogleVoiceIds.Network;
        return Task.FromResult(new MessageActionOptions(!voice, voice ? [] : ["❤️", "😂", "😮", "😢", "👍", "👎"], mine,
            CanEdit: message.IsOutgoing && chat.Network == SampleWorld.MessengerNetwork, CanDeleteForMe: true, CanDeleteForEveryone: message.IsOutgoing, AnyReaction: !voice));
    }

    public async Task<SendReceipt> ReplyAsync(string chatId, string messageId, string text, CancellationToken cancellationToken = default)
    {
        if (Herm(chatId)) throw Refused($"reply to a message");
        await TakingAsync(cancellationToken).ConfigureAwait(false);
        return Send(chatId, text, world.Message(chatId, messageId)?.Id ?? throw Missing());
    }

    public Task ReactAsync(string chatId, string messageId, string reaction, bool remove, CancellationToken cancellationToken = default)
    {
        if (Herm(chatId)) throw Refused($"react to a message");
        var chat = world.Find(chatId) ?? throw Missing();
        var self = Self(chat);
        var changed = world.ChangeMessage(chatId, messageId, message => message with
        {
            Reactions = [.. message.Reactions.Where(r => r.ParticipantId != self), .. remove ? Array.Empty<MessageReaction>() : [new MessageReaction(reaction, self)]],
        });
        if (changed is null) throw Missing();
        Raise(new RealtimeEvent(RealtimeKind.MessageChanged, chatId, [messageId], IsNewMessage: false));
        return Task.CompletedTask;
    }

    // ---- Deleting a whole conversation (IChatDeletion), as the services do: Instagram deletes nothing from here ----

    public Task DeleteChatAsync(string chatId, CancellationToken cancellationToken = default)
    {
        if (Herm(chatId)) throw Refused($"delete this conversation");
        var chat = world.Find(chatId) ?? throw Missing();
        if (chat.Network == SampleWorld.InstagramNetwork) throw new BackendException(BackendFailure.Unsupported, $"Instagram conversations can't be deleted from Messages.");
        if (!world.Remove(chatId)) throw Missing();
        Raise(new RealtimeEvent(RealtimeKind.ChatDeleted, chatId, [chatId]));
        return Task.CompletedTask;
    }

    // ---- Deleting and editing (IMessageMutations), as the options above offer them ----

    public Task DeleteAsync(string chatId, string messageId, bool forEveryone, CancellationToken cancellationToken = default)
    {
        if (Herm(chatId)) throw Refused($"remove a message");
        if (forEveryone)
        {
            if (world.ChangeMessage(chatId, messageId, message => message with { IsDeleted = true, Text = null, Attachments = [] }) is null) throw Missing();
            Raise(new RealtimeEvent(RealtimeKind.MessageChanged, chatId, [messageId], IsNewMessage: false));
        }
        else
        {
            var removed = false;
            if (!world.Change(chatId, chat => removed = chat.Messages.RemoveAll(m => m.Id == messageId) > 0) || !removed) throw Missing();
            Raise(new RealtimeEvent(RealtimeKind.MessageDeleted, chatId, [messageId]));
        }
        return Task.CompletedTask;
    }

    public Task EditAsync(string chatId, string messageId, string? originalText, string text, CancellationToken cancellationToken = default)
    {
        if (Herm(chatId)) throw Refused($"edit a message");
        if (world.ChangeMessage(chatId, messageId, message => message with { Text = text, EditedAt = DateTimeOffset.UtcNow }) is null) throw Missing();
        Raise(new RealtimeEvent(RealtimeKind.MessageChanged, chatId, [messageId], IsNewMessage: false));
        return Task.CompletedTask;
    }

    // ---- Files sent to the sample (IAttachmentBackend): kept in memory, so a photo sent from the phone reads back like any other ----

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> sent = new();
    private const string SentPrefix = "sample-sent:";
    private const long SentLimit = 16L * 1024 * 1024;

    public Task<SendPermission> GetPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Herm(chatId) ? H.GetPermissionAsync(chatId, cancellationToken) :
        Task.FromResult(world.Find(chatId) is null ? new SendPermission(false, $"That conversation isn't in the sample.") : new SendPermission(true, $""));

    public Task<SendPermission> GetFilePermissionAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default) => Herm(chatId) ? H.GetFilePermissionAsync(chatId, file, cancellationToken) :
        Task.FromResult(file.Length > SentLimit ? new SendPermission(false, $"The sample takes files up to 16 MB.") : new SendPermission(true, $""));

    public Task<AttachmentCaptionSupport> GetCaptionSupportAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default) =>
        Herm(chatId) ? H.GetCaptionSupportAsync(chatId, file, cancellationToken) : Task.FromResult(new AttachmentCaptionSupport(true, 2000));

    public async Task<SendReceipt> SendAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default, string? caption = null)
    {
        if (Herm(chatId)) return await H.SendAsync(chatId, file, cancellationToken, caption).ConfigureAwait(false);
        var chat = world.Find(chatId) ?? throw Missing();
        if (file.Length > SentLimit) throw new BackendException(BackendFailure.Unavailable, $"The sample takes files up to 16 MB.");
        await TakingAsync(cancellationToken).ConfigureAwait(false);
        if (timing.RefuseSends) throw new SendException(false, $"The sample refuses this send.");
        return SendFiles(chat, [await KeepAsync(file, cancellationToken).ConfigureAwait(false)], caption);
    }

    // Messenger puts two to ten still photos in one message, as the real backend's album does (MessengerBackend.CanSendBatch); the others send one at a time.
    public bool CanSendBatch(string chatId, IReadOnlyList<AttachmentFile> files) =>
        !Herm(chatId) && world.Find(chatId) is { Network: SampleWorld.MessengerNetwork } && files.Count is >= 2 and <= 10 &&
        files.All(file => file.MimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) && !file.MimeType.Equals("image/gif", StringComparison.OrdinalIgnoreCase));

    public async Task<SendReceipt> SendBatchAsync(string chatId, IReadOnlyList<AttachmentFile> files, CancellationToken cancellationToken = default)
    {
        var chat = world.Find(chatId) ?? throw Missing();
        if (!CanSendBatch(chatId, files)) throw new BackendException(BackendFailure.Unavailable, $"Messenger can group two to ten still photos at a time.");
        await TakingAsync(cancellationToken).ConfigureAwait(false);
        if (timing.RefuseSends) throw new SendException(false, $"The sample refuses this send.");
        var attachments = new List<MessageAttachment>();
        foreach (var file in files) attachments.Add(await KeepAsync(file, cancellationToken).ConfigureAwait(false));
        // One message per photo, named in order by the receipt, as Messenger keeps an album (MessengerBackend.SendBatchAsync): a phone that waited for
        // one message holding every photo drew the album twice and stopped.
        var ids = attachments.Select((attachment, index) => index == timing.MissingAlbumCopy
            ? "sample-missing:" + Guid.NewGuid().ToString("N") : SendFiles(chat, [attachment], null).PendingMessageId).ToArray();
        return new SendReceipt(chatId, ids[0], ids);
    }

    private async Task<MessageAttachment> KeepAsync(AttachmentFile file, CancellationToken cancellationToken)
    {
        using var bytes = new MemoryStream();
        await using (var source = await file.OpenRead(cancellationToken).ConfigureAwait(false)) await source.CopyToAsync(bytes, cancellationToken).ConfigureAwait(false);
        if (bytes.Length > SentLimit) throw new BackendException(BackendFailure.Unavailable, $"The sample takes files up to 16 MB.");
        var key = SentPrefix + Guid.NewGuid().ToString("N");
        sent[key] = bytes.ToArray();
        var picture = file.MimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
        // A voice message is audio with its length, as the services hand one back.
        return new MessageAttachment(file.Name, picture ? "img" : file.IsVoiceNote ? "audio" : "file", file.MimeType, bytes.Length, file.IsVoiceNote, false, false,
            Id: key, DurationSeconds: file.DurationSeconds);
    }

    private SendReceipt SendFiles(SampleWorld.Chat chat, IReadOnlyList<MessageAttachment> attachments, string? caption)
    {
        var chatId = chat.Id;
        var self = Self(chat);
        var settles = chat.Network == SampleWorld.GoogleNetwork && attachments.Any(a => a.Type == "img");
        if (settles) attachments = [.. attachments.Select(a => a.Type == "img" ? a with { Availability = "preview" } : a)];
        var message = world.Add(chatId, (id, at) => new ChatMessage(id, chatId, self, "You", at, SampleWorld.SortKey(at), caption, "text", true, false, false, null, null,
            [.. attachments], [], new MessageDelivery("SUCCESS", null, null, null, new Dictionary<string, bool?>()), chat.Transport)) ?? throw Missing();
        Raise(new RealtimeEvent(RealtimeKind.MessageChanged, chatId, [message.Id], IsNewMessage: false));
        Raise(new RealtimeEvent(RealtimeKind.ChatChanged, chatId, [chatId]));
        if (settles) _ = SettleAsync(chatId, message.Id);
        _ = OtherSideAsync(chat, message.Id, Interlocked.Increment(ref sends));
        return new SendReceipt(chatId, message.Id);
    }

    // A photo sent on Google comes back under a new key twice while its upload settles, as the helper names it by Google's media ids (media.go
    // mediaDescriptor): first a preview with the thumbnail's id, then whole with the media's. The bytes are the same here.
    private async Task SettleAsync(string chatId, string messageId)
    {
        foreach (var whole in new[] { false, true })
        {
            await Task.Delay(600).ConfigureAwait(false);
            if (world.ChangeMessage(chatId, messageId, m => m with { Attachments = [.. m.Attachments.Select(a => a.Type != "img" || a.Id is not { } old ? a : Rekey(a, old, whole))] }) is null) return;
            Raise(new RealtimeEvent(RealtimeKind.MessageChanged, chatId, [messageId], IsNewMessage: false));
        }
    }

    private MessageAttachment Rekey(MessageAttachment attachment, string old, bool whole)
    {
        var key = SentPrefix + Guid.NewGuid().ToString("N");
        sent[key] = sent[old];
        return attachment with { Id = key, Availability = whole ? null : "preview" };
    }

    public bool CanSave(MessageAttachment attachment) => HermesBackend.OwnsMedia(attachment) ? Hermes?.CanSave(attachment) == true :
        attachment.Id is { } id && (sent.ContainsKey(id) || SampleWorld.Picture(id) is not null || SampleWorld.Photo(id) is not null || SampleAudio.Of(id) is not null);

    // A voicemail or voice message is its chime; anything else is the picture itself.
    public async Task CopyToAsync(MessageAttachment attachment, Stream destination, CancellationToken cancellationToken = default) =>
        await destination.WriteAsync(SampleAudio.Of(attachment.Id) ?? await ReadImageAsync(attachment, cancellationToken).ConfigureAwait(false), cancellationToken)
            .ConfigureAwait(false);

    public Task<byte[]> ReadImageAsync(MessageAttachment attachment, CancellationToken cancellationToken = default, bool inline = false)
    {
        if (HermesBackend.OwnsMedia(attachment)) return H.ReadImageAsync(attachment, cancellationToken);
        if (attachment.Id is { } kept && sent.TryGetValue(kept, out var bytes)) return Task.FromResult(bytes);
        // A face: the person's photo.
        if (attachment.SourceUrl is { } source && source.StartsWith(SampleWorld.FaceSource, StringComparison.Ordinal))
            return SamplePictures.Face(source[SampleWorld.FaceSource.Length..]) is { } face ? Task.FromResult(face)
                : throw new BackendException(BackendFailure.Unavailable, $"That picture isn't in the sample.");
        // A photo sent in a conversation, whole: a small one already, so a conversation draws the same bytes.
        if (SampleWorld.Photo(attachment.Id) is { } photo) return Task.FromResult(photo);
        if (SampleWorld.Picture(attachment.Id) is not { } picture) throw new BackendException(BackendFailure.Unavailable, $"That picture isn't in the sample.");
        // The smaller copy a conversation draws, as a provider's preview is: the longer side 480.
        var (width, height) = inline ? Fit(picture.Width, picture.Height, 480) : (picture.Width, picture.Height);
        return Task.FromResult(SamplePictures.Png(picture.Art, width, height));
    }

    public async Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken cancellationToken)
    {
        // Hermes's feed runs beside the sample's own, one event at a time into the server.
        using var one = new SemaphoreSlim(1, 1);
        async Task Receive(RealtimeEvent change, CancellationToken token)
        {
            await one.WaitAsync(token).ConfigureAwait(false);
            try { await receive(change, token).ConfigureAwait(false); }
            finally { one.Release(); }
        }
        using var both = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var agent = Hermes is { } hermes ? Task.Run(() => hermes.RunAsync(Receive, both.Token), both.Token) : Task.CompletedTask;
        try
        {
            await Receive(new RealtimeEvent(RealtimeKind.Connected), cancellationToken).ConfigureAwait(false);
            await foreach (var change in events.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                await Receive(change, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await both.CancelAsync().ConfigureAwait(false);
            try { await agent.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
    }

    /// <summary>
    /// A new message from the other side of <paramref name="chatId"/>, as if it had just arrived: what a console line asks for. <paramref name="callKind"/>
    /// ("missed", "voicemail") makes it a call record instead, with <paramref name="text"/> as a voicemail's transcript.
    /// </summary>
    public ChatMessage? Arrive(string chatId, string text, string? callKind = null)
    {
        var chat = world.Find(chatId);
        if (chat is null) return null;
        var from = chat.People[Random.Shared.Next(chat.People.Count)];
        var message = world.Add(chatId, (id, at) => new ChatMessage(id, chatId, from.Id, from.DisplayName, at, SampleWorld.SortKey(at), callKind == "missed" ? null : text, callKind is null ? "text" : "call", false, false, false,
            null, null, [], [], new MessageDelivery(null, null, null, null, new Dictionary<string, bool?>()), chat.Transport, CallKind: callKind));
        if (message is null) return null;
        Raise(new RealtimeEvent(RealtimeKind.MessageChanged, chatId, [message.Id], IsNewMessage: true, ReceivedAt: world.Now));
        Raise(new RealtimeEvent(RealtimeKind.ChatChanged, chatId, [chatId]));
        return message;
    }

    private SendReceipt Send(string chatId, string text, string? replyTo)
    {
        var chat = world.Find(chatId) ?? throw Missing();
        var self = Self(chat);
        var message = world.Add(chatId, (id, at) => new ChatMessage(id, chatId, self, "You", at, SampleWorld.SortKey(at), text, "text", true, false, false, null, replyTo, [], [],
            new MessageDelivery("SUCCESS", null, null, null, new Dictionary<string, bool?>()), chat.Transport)) ?? throw Missing();
        Raise(new RealtimeEvent(RealtimeKind.MessageChanged, chatId, [message.Id], IsNewMessage: false));
        Raise(new RealtimeEvent(RealtimeKind.ChatChanged, chatId, [chatId]));
        _ = OtherSideAsync(chat, message.Id, Interlocked.Increment(ref sends));
        return new SendReceipt(chatId, message.Id);
    }

    // Delivered, then read where the route says so (not SMS, not Google Voice), then a one-to-one conversation answers.
    private async Task OtherSideAsync(SampleWorld.Chat chat, string messageId, int count)
    {
        try
        {
            await Task.Delay(timing.Delivered).ConfigureAwait(false);
            Receipt(chat.Id, messageId, delivery => delivery with { DeliveredParticipantCount = 1 });
            if (chat.Transport != "SMS" && chat.Network != GoogleVoiceIds.Network)
            {
                await Task.Delay(timing.Read).ConfigureAwait(false);
                var readers = chat.People.ToDictionary(p => p.Id, _ => (bool?)true);
                Receipt(chat.Id, messageId, delivery => delivery with { Seen = true, SeenAt = world.Now, SeenBy = readers, ReadMark = [.. readers.Keys] });
            }
            if (chat.Group) return;
            Types(chat, true);
            await Task.Delay(timing.Reply).ConfigureAwait(false);
            Types(chat, false);
            Arrive(chat.Id, Answers[(count - 1) % Answers.Length]);
        }
        catch (Exception failure)
        {
            Console.Error.WriteLine($"sample other side failed type={failure.GetType().Name}");
        }
    }

    private void Receipt(string chatId, string messageId, Func<MessageDelivery, MessageDelivery> change)
    {
        if (world.ChangeMessage(chatId, messageId, message => message with { Delivery = change(message.Delivery) }) is null) return;
        Raise(new RealtimeEvent(RealtimeKind.MessageChanged, chatId, [messageId], IsNewMessage: false, ReceiptOnly: true));
    }

    private void Raise(RealtimeEvent change) => events.Writer.TryWrite(change);

    private ChatSummary Chat(string chatId) => world.Summary(chatId) ?? throw Missing();

    private static string Self(SampleWorld.Chat chat) => chat.Network == GoogleVoiceIds.Network ? SampleWorld.Voice("self") : chat.AccountId;

    private static BackendException Missing() => new(BackendFailure.Unavailable, $"That conversation isn't in the sample.");

    private static (int Width, int Height) Fit(int width, int height, int longest)
    {
        var scale = Math.Min(1.0, (double)longest / Math.Max(width, height));
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }
}
