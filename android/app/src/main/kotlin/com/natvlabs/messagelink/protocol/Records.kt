package com.natvlabs.messagelink.protocol

import kotlinx.serialization.SerialName
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.JsonElement
import java.time.Instant

// The records the phone reads and sends, member for member as src/MessageLink.Core and src/MessageLink.Protocol define them (the names are the wire's;
// tests/MessageLink.ContractTests/Fixtures/protocol-wire-*.json lists every one). Only what the phone uses is here: an unknown member is skipped, and
// every member has a default so a missing one reads as .NET reads it. A shared row's value reads with RowJson, the same records in PascalCase.

typealias Iso = @Serializable(with = InstantSerializer::class) Instant

@Serializable
data class Page<T>(
    val items: List<T> = emptyList(),
    val hasMore: Boolean = false,
    val oldestCursor: String? = null,
    val newestCursor: String? = null,
    val isRefreshing: Boolean = false,
    val warning: String? = null,
    /** Scopes whose provider failed to answer: their rows from the last read stand, rather than being taken as gone. */
    val unavailableScopes: List<String>? = null,
)

@Serializable
data class ChatAccount(
    val id: String = "",
    val network: String = "",
    val displayName: String = "",
    val status: String = "",
    val bridgeId: String = "",
    val provider: String = "",
)

@Serializable
data class ChatParticipant(
    val id: String = "",
    val displayName: String = "",
    val avatarUrl: String? = null,
    val isSelf: Boolean? = null,
    val phone: String? = null,
    val username: String? = null,
    val isContact: Boolean? = null,
)

/** Unknown stays unknown: a capability the provider did not state is never taken as allowed. */
@Serializable
data class ChatCapabilities(
    val reply: Int? = null,
    val edit: Int? = null,
    val delete: Int? = null,
    val reaction: Int? = null,
    val readReceipts: Boolean? = null,
    val typingNotifications: Boolean? = null,
    val maxTextLength: Int? = null,
)

@Serializable
data class ChatSummary(
    val id: String = "",
    val accountId: String = "",
    val title: String = "",
    val network: String = "",
    /** "single" or "group". */
    val type: String = "single",
    val lastActivity: Iso? = null,
    val unreadCount: Int = 0,
    val isMuted: Boolean = false,
    val isPinned: Boolean = false,
    val isArchived: Boolean = false,
    val isReadOnly: Boolean = false,
    /** Not a web address: an opaque picture source read through media.read. */
    val avatarUrl: String? = null,
    val preview: ChatMessage? = null,
    val memberChatIds: List<String> = emptyList(),
    val defaultMemberChatId: String? = null,
    val mergedIntoChatId: String? = null,
    val capabilities: ChatCapabilities = ChatCapabilities(),
    val participants: List<ChatParticipant> = emptyList(),
    val participantCount: Int = 0,
    /** Google Messages' route for the next text ("RCS", "SMS"). */
    val expectedTransport: String? = null,
    val avatarColor: String? = null,
    val isEncrypted: Boolean? = null,
    val isMarkedUnread: Boolean = false,
    val isSpam: Boolean = false,
    val snoozedUntil: Iso? = null,
    val isCallHistory: Boolean = false,
    val mutedUntil: Iso? = null,
    val readUpTo: Iso? = null,
    /** A mute the service itself reports (Messenger); the PC folds it into its own, unless it set this one aside. */
    val serviceMute: ServiceMute? = null,
) {
    val isGroup get() = type == "group"
}

@Serializable
data class MessageAttachment(
    val name: String? = null,
    /** "img", "video", "audio" or "file". */
    val type: String = "file",
    val mimeType: String? = null,
    val size: Long? = null,
    val isVoiceNote: Boolean = false,
    val isGif: Boolean = false,
    val isSticker: Boolean = false,
    val id: String? = null,
    val sourceUrl: String? = null,
    val width: Double? = null,
    val height: Double? = null,
    val availability: String? = null,
    val link: String? = null,
    val play: Boolean = false,
    val description: String? = null,
    val caption: String? = null,
    val durationSeconds: Double? = null,
    val actionTitle: String? = null,
) {
    /** The file was deleted from the server's file store (a Hermes file deleted on the server's page): its name stays, with nothing to fetch it by. */
    val isDeleted get() = availability == DELETED

    companion object {
        const val DELETED = "deleted"
    }
}

@Serializable
data class MessageReaction(val key: String = "", val participantId: String = "")

@Serializable
data class MessageDelivery(
    val sendState: String? = null,
    val deliveredParticipantCount: Int? = null,
    val seen: Boolean? = null,
    val seenAt: Iso? = null,
    val seenBy: Map<String, Boolean?> = emptyMap(),
    val readMark: List<String>? = null,
)

@Serializable
data class ChatMessage(
    val id: String = "",
    val chatId: String = "",
    val senderId: String = "",
    val senderName: String? = null,
    val timestamp: Iso = Instant.EPOCH,
    val sortKey: String = "",
    val text: String? = null,
    /** "text" or "system". */
    val type: String? = null,
    val isOutgoing: Boolean = false,
    val isDeleted: Boolean = false,
    val isHidden: Boolean = false,
    val editedAt: Iso? = null,
    val replyToId: String? = null,
    val attachments: List<MessageAttachment> = emptyList(),
    val reactions: List<MessageReaction> = emptyList(),
    val delivery: MessageDelivery = MessageDelivery(),
    /** Google Messages' route this message took ("RCS", "SMS"). */
    val transport: String? = null,
    val encryptionSwitch: Boolean? = null,
    /** "missed" or "voicemail" on a call record. */
    val callKind: String? = null,
    val isEncrypted: Boolean? = null,
    /** The id a send's receipt named this message by, where the provider answers a receipt with another id than the message's (Google). */
    val pendingId: String? = null,
    /**
     * A button a service's own line carries (Messenger's "View buyer profile" after a Marketplace buyer's first line); on a message, a link under it
     * ("Answer in Messenger" under a Marketplace Assistant question, whose buttons only Messenger can press).
     */
    val action: NoticeAction? = null,
    /** On a message of type "approval" (protocol 32): a command Hermes holds for approval, and how the request stands. */
    val approval: AgentApproval? = null,
)

/** A button on a service's own line: its words, and the https address it opens (the PC's NoticeAction). */
@Serializable
data class NoticeAction(val title: String = "", val url: String = "")

/**
 * What Hermes asks to run (the PC's AgentApproval): the command with its secrets already removed by Hermes, why it was held, how the request stands
 * ([ApprovalState]), when Hermes stops waiting and denies it, and whether Hermes's own safety check advised against it.
 */
@Serializable
data class AgentApproval(
    val command: String = "", val description: String? = null, val state: String = "", val expires: Iso? = null, val advised: Boolean = false,
    /** Too long to keep whole: what is shown isn't all of it, so it can only be denied here. */
    val cut: Boolean = false,
) {
    /** Still answerable: waiting, or answered with an outcome not known. */
    val pending get() = state == ApprovalState.Pending || state == ApprovalState.Unknown
}

object ApprovalState {
    const val Pending = "pending"
    const val Unknown = "unknown"
    const val Approved = "approved"
    const val Denied = "denied"
    const val Expired = "expired"
    const val Closed = "closed"
}

@Serializable
enum class RealtimeKind {
    @SerialName("connected") Connected,
    @SerialName("disconnected") Disconnected,
    @SerialName("authenticationRequired") AuthenticationRequired,
    @SerialName("resyncRequired") ResyncRequired,
    @SerialName("chatChanged") ChatChanged,
    @SerialName("chatDeleted") ChatDeleted,
    @SerialName("messageChanged") MessageChanged,
    @SerialName("messageDeleted") MessageDeleted,
    /** A kind a newer server added: ignored. */
    Unknown,
}

@Serializable
data class RealtimeEvent(
    val kind: RealtimeKind = RealtimeKind.Unknown,
    val chatId: String? = null,
    val ids: List<String>? = null,
    val isNewMessage: Boolean? = null,
    val receivedAt: Iso? = null,
    val scope: String? = null,
    val receiptOnly: Boolean = false,
    val signInOnly: Boolean = false,
    val isHistory: Boolean = false,
)

@Serializable
data class EventsSubscribed(val epoch: String = "", val head: Long = 0, val resync: Boolean = false)

/**
 * One connection scope in the host's state (ServerState.cs). [health] and [reason]: the account's health in the server's words (AccountHealths); a server
 * from before them says only the flags, [waitsOnSignIn] among them: the service stopped for sign-in and waits on the user until it connects.
 */
@Serializable
data class ScopeState(
    val scope: String = "", val connected: Boolean = false, val configured: Boolean = false, val needsSignInOnly: Boolean = false, val waitsOnSignIn: Boolean = false,
    val health: String? = null, val reason: String? = null,
)

@Serializable
data class HostIdentity(val googlePaired: Boolean = false, val localKey: String? = null, val savedScopes: List<AccountScope> = emptyList())

/** One account's one-way scope (IServerIdentity.cs): what its saved rows are filed under, a Messenger draft among them. */
@Serializable
data class AccountScope(val accountId: String = "", val scope: String = "")

/** The host's pushed state, as much of it as the phone reads: which services are connected, the key its shared rows are filed under, and what it can do. */
@Serializable
data class HostState(
    val scopes: List<ScopeState> = emptyList(), val identity: HostIdentity? = null, val limits: HostLimits? = null, val typing: TypingState? = null,
    /** Hermes, when the host runs it (protocol 31): the address and each profile's name, title and state. Never a key. */
    val hermes: HermesAccountState? = null,
)

/** One Hermes profile: [status] is unchecked, connected, unreachable, key_rejected or no_profile; its thread is hermes:<name>. */
@Serializable
data class HermesAgentState(val name: String = "", val title: String? = null, val status: String = "", val hasKey: Boolean = true)

/** Hermes as the server's page set it up: the address and each profile. Never a key. */
@Serializable
data class HermesAccountState(val address: String? = null, val agents: List<HermesAgentState> = emptyList())

/** Whether the host passes on the typing of others ([canReceive]) and this device's ([canSend]). Absent is neither. */
@Serializable
data class TypingState(val canReceive: Boolean = false, val canSend: Boolean = false)

/**
 * HostLimits, as much as the phone reads: [firesScheduled], the server keeps and sends Send later itself (scheduled.*); [repeats], it keeps and sends
 * repeating prompts in Hermes threads (repeats.*, protocol 31). Absent is false.
 */
@Serializable
data class HostLimits(val firesScheduled: Boolean = false, val maxFirstMessageLength: Int = 0, val repeats: Boolean = false)

@Serializable
data class SharedRow(val key: String = "", val rev: Long = 0, val value: JsonElement? = null, val deleted: Boolean = false, val size: Int = 0) {
    /** The value did not come with the row: read it with state.get. */
    val sizeOnly get() = !deleted && value == null
}

@Serializable
data class SharedPosition(val epoch: String, val rev: Long)

@Serializable
data class StateSyncParams(val since: SharedPosition? = null, val limit: Int? = null, val snapshot: Boolean = false)

@Serializable
data class StateSyncResult(val epoch: String = "", val rev: Long = 0, val reset: Boolean = false, val rows: List<SharedRow> = emptyList(), val more: Boolean = false)

@Serializable
data class StateGetParams(val keys: List<String>)

@Serializable
data class StateGetResult(val rows: List<SharedRow> = emptyList())

@Serializable
data class SharedChange(val epoch: String = "", val rev: Long = 0, val rows: List<SharedRow> = emptyList())

/** One row to write (state.put): no value deletes it; [ifRev] 0 creates only, n writes only while the row is at rev n, none is last writer wins. */
@Serializable
data class SharedWrite(val key: String, val value: JsonElement? = null, val ifRev: Long? = null)

/** [clientOpId] makes it at most once: the same id with the same writes is answered as the first time. [epoch] goes with conditional writes. */
@Serializable
data class StatePutParams(val clientOpId: String, val writes: List<SharedWrite>, val epoch: String? = null)

/** "written", "conflict" (with the host's [current] row, a size only past 64 KiB, none when it has no row) or "refused". */
@Serializable
data class SharedWriteResult(val key: String = "", val status: String = "", val rev: Long = 0, val current: SharedRow? = null)

@Serializable
data class StatePutResult(val rev: Long = 0, val results: List<SharedWriteResult> = emptyList())

@Serializable
data class SendReceipt(val chatId: String = "", val pendingMessageId: String = "", val pendingMessageIds: List<String>? = null)

@Serializable
data class MediaChunk(val data: String = "", val total: Long = 0)

@Serializable
enum class OpState {
    @SerialName("running") Running,
    @SerialName("done") Done,
    @SerialName("failed") Failed,
    @SerialName("unknown") Unknown,
}

@Serializable
data class OpStatus(val state: OpState = OpState.Unknown, val result: JsonElement? = null, val error: ProtocolError? = null)

@Serializable
enum class ChatSetting {
    @SerialName("archived") Archived,
    @SerialName("markedUnread") MarkedUnread,
    @SerialName("muted") Muted,
    @SerialName("pinned") Pinned,
    @SerialName("spam") Spam,
}

// ---- Params ----

@Serializable data class ChatsListParams(val olderThan: String? = null)
@Serializable data class ChatsSyncParams(val since: String? = null, val page: String? = null, val recheck: List<String>? = null)
@Serializable data class ChatsSyncResult(
    val items: List<ChatSummary>, val removed: List<String>, val reset: Boolean,
    val revision: String? = null, val nextPage: String? = null, val restart: Boolean = false,
    val unavailableScopes: List<String>? = null,
)
@Serializable data class ChatIdParams(val chatId: String)
@Serializable data class MessagesPageParams(val chatId: String, val olderThan: String? = null)
@Serializable data class MessageIdParams(val chatId: String, val messageId: String)
@Serializable data class EventsSubscribeParams(val since: Long? = null, val epoch: String? = null, val typing: Boolean = false)
@Serializable data class OpStatusParams(val clientOpId: String)

/** [admitted]: the private reading gate let this read through. [explicit]: the person asked for it by name; an automatic read is not. */
@Serializable data class MarkReadParams(val chatId: String, val messageId: String, val admitted: Boolean, val explicit: Boolean)

@Serializable data class SendTextParams(val clientOpId: String, val chatId: String, val text: String)

/** Whether a conversation takes a message now, and the provider's words when it does not. */
@Serializable data class SendPermission(val allowed: Boolean = false, val reason: String = "", val maxTextLength: Int? = null, val pending: Boolean = false, val caution: String? = null)

/** What a message offers (IMessageActions.GetOptionsAsync): unknown is unavailable, so only what is listed is offered. */
@Serializable data class MessageActionOptions(val canReply: Boolean = false, val addReactions: List<String> = emptyList(), val removeReactions: List<String> = emptyList(),
    val canEdit: Boolean = false, val canDeleteForMe: Boolean = false, val canDeleteForEveryone: Boolean = false,
    /** Any other single emoji is taken too ([isReactionEmoji]), from the full picker; false from a server that does not say. */
    val anyReaction: Boolean = false) {
    /** Whether [emoji] can be added: one of the short row, or any single emoji where the service takes any. */
    fun canAdd(emoji: String) = emoji in addReactions || anyReaction && own(emoji) == null && isReactionEmoji(emoji)

    /** This account's reaction that is [emoji], as the service wrote it, whatever variation selector the picker gave (services write ❤ and ❤️ either way). */
    fun own(emoji: String): String? = removeReactions.firstOrNull { bareEmoji(it) == bareEmoji(emoji) }
}

/** [key] without its variation selectors (U+FE0E, U+FE0F). */
internal fun bareEmoji(key: String) = key.replace("\uFE0F", "").replace("\uFE0E", "")

/**
 * One emoji as a person picks it, as the PC's ReactionKey.IsEmoji: one grapheme of at least one emoji symbol, with no letter, space or control in it, a digit,
 * # or * only as a keycap's base (1️⃣). Anything else as a "reaction" would reach the other person as words.
 */
fun isReactionEmoji(key: String): Boolean {
    if (key.isEmpty() || key.length > 32) return false
    val graphemes = java.text.BreakIterator.getCharacterInstance().apply { setText(key) }
    if (graphemes.next() != key.length) return false
    val keycap = key.contains('\u20E3')
    var symbol = keycap
    var i = 0
    while (i < key.length) {
        val c = key.codePointAt(i)
        if (Character.isWhitespace(c) || Character.isSpaceChar(c) || Character.isISOControl(c) || Character.isLetter(c)) return false
        if (Character.isDigit(c) && !keycap) return false
        if (Character.getType(c) == Character.OTHER_SYMBOL.toInt()) symbol = true
        i += Character.charCount(c)
    }
    return symbol
}
@Serializable data class ReplyParams(val clientOpId: String, val chatId: String, val messageId: String, val text: String)
@Serializable data class DeleteParams(val clientOpId: String, val chatId: String, val messageId: String, val forEveryone: Boolean)
@Serializable data class EditParams(val clientOpId: String, val chatId: String, val messageId: String, val originalText: String?, val text: String)
@Serializable data class ReactParams(val clientOpId: String, val chatId: String, val messageId: String, val reaction: String, val remove: Boolean)
@Serializable data class ChatSetParams(val clientOpId: String, val chatId: String, val setting: ChatSetting, val value: Boolean)

/** A change to a conversation as a whole (chats.delete). */
@Serializable data class ChatMutationParams(val clientOpId: String, val chatId: String)

/** [inline]: the smaller copy a conversation draws; without it, the picture itself. [save]: the file as saved. */
@Serializable data class MediaReadParams(val attachment: MessageAttachment, val offset: Long, val count: Int, val inline: Boolean = false, val save: Boolean = false)

/** What this device says of itself (client.state): all four are required. */
@Serializable data class ClientStateParams(val presence: Boolean, val busy: Boolean, val privateReading: List<String>, val linkPreviews: Boolean)

@Serializable data class PairJoinParams(val deviceName: String)
@Serializable data class PairJoinStarted(val requestId: String = "", val commitment: String = "")
@Serializable data class PairJoinNonceParams(val requestId: String, val clientNonce: String)
@Serializable data class PairJoinNonce(val serverNonce: String = "", val expiresSeconds: Int = 0)
@Serializable data class PairJoinRequestParams(val requestId: String)
@Serializable data class PairJoinApproved(val proof: String = "", val finishSeconds: Int = 0)
@Serializable data class PairClaimed(val deviceId: String = "", val token: String = "")
/** The pairing code as the server printed it, and the name it lists the device as (NetworkPairing.ClaimMethod). */
@Serializable data class PairClaimParams(val code: String, val deviceName: String)

object Methods {
    const val AccountsList = "accounts.list"
    const val ChatsList = "chats.list"
    const val ChatsSync = "chats.sync"
    const val HistorySync = "history.sync"
    const val HistoryOlder = "history.older"
    const val HistoryChanges = "history.changes"
    const val HistoryFeed = "history.feed"
    const val HistoryVerify = "history.verify"
    const val ChatsGet = "chats.get"
    const val ChatsSet = "chats.set"
    const val ChatsCanMarkRead = "chats.canMarkRead"
    const val ChatsMarkRead = "chats.markRead"
    const val MessagesPage = "messages.page"
    const val MessagesResolve = "messages.resolve"
    const val MessagesSend = "messages.send"
    const val MessagesReply = "messages.reply"
    const val MessagesReact = "messages.react"
    const val MessagesActionOptions = "messages.actionOptions"
    const val MessagesDelete = "messages.delete"
    const val MessagesEdit = "messages.edit"
    const val ChatsSendPermission = "chats.sendPermission"
    const val MediaRead = "media.read"
    const val OpsStatus = "ops.status"
    const val EventsSubscribe = "events.subscribe"
    const val StateSync = "state.sync"
    const val StateGet = "state.get"
    const val StatePut = "state.put"
    const val MediaUploadBegin = "media.uploadBegin"
    const val MediaUploadChunk = "media.uploadChunk"
    const val MediaUploadEnd = "media.uploadEnd"
    const val MediaUploadAbort = "media.uploadAbort"
    const val AttachmentsSend = "attachments.send"
    const val AttachmentsFilePermission = "attachments.filePermission"
    const val AttachmentsCaptionSupport = "attachments.captionSupport"
    const val ChatsDelete = "chats.delete"
    const val AttachmentsCanSendBatch = "attachments.canSendBatch"
    const val AttachmentsSendBatch = "attachments.sendBatch"
    const val TypingSet = "typing.set"
    const val TypingNoteActivity = "typing.noteActivity"
    const val PushOffer = "push.offer"
    const val PushRegister = "push.register"
    const val ContactsOptions = "contacts.options"
    const val ContactsFind = "contacts.find"
    const val ContactsFrequent = "contacts.frequent"
    const val ContactsFindDirect = "contacts.findDirect"
    const val ContactsStartDirect = "contacts.startDirect"
    const val ContactsStartWithMessage = "contacts.startWithMessage"
    const val GroupsOptions = "groups.options"
    const val GroupsCreate = "groups.create"
    const val ScheduledCreate = "scheduled.create"
    const val ScheduledEdit = "scheduled.edit"
    const val ScheduledCancel = "scheduled.cancel"
    const val ScheduledSendNow = "scheduled.sendNow"
    /**
     * Takes the server's record of a send that failed or may not have gone (a refused: row) away, for every device. Nothing is sent. The wire name
     * says outbox because these rows were outbox: rows before protocol 35.
     */
    const val RefusedDismiss = "outbox.dismiss"
    /** Google Messages' conversations the server keeps, older and archived ones beyond its list included; read from its memory, never from Google. */
    const val AccountsGoogleKnownConversations = "accounts.google.knownConversations"
    const val HermesNewConversation = "accounts.hermes.newConversation"
    const val HermesAnswerApproval = "accounts.hermes.answerApproval"
    const val RepeatsCreate = "repeats.create"
    const val RepeatsCancel = "repeats.cancel"
    const val ClientState = "client.state"
    const val JoinStart = "pair.join"
    const val JoinNonce = "pair.joinNonce"
    const val JoinWait = "pair.joinWait"
    const val JoinFinish = "pair.joinFinish"
    const val JoinAck = "pair.joinAck"
    const val PairClaim = "pair.claim"
}

/** A mute the service reports: until when, or null for one until turned off. [key] is how the PC names it when it sets one aside (ServiceMute.Key). */
@Serializable
data class ServiceMute(val until: Iso? = null) {
    val key: Long get() = until?.toEpochMilli() ?: -1
    fun holdsAt(now: Instant) = until == null || until.isAfter(now)
}

// ---- Sending files (media.upload*, attachments.send): the bytes go up first under a handle, and the send names it (MediaTransfer.cs) ----

@Serializable
data class UploadBeginParams(val mimeType: String, val length: Long, val fileName: String)

@Serializable
data class UploadBegun(val uploadId: String = "")

/** [data] is base64, at most [UPLOAD_CHUNK] bytes before encoding (UploadStore.MaxChunkBytes). */
@Serializable
data class UploadChunkParams(val uploadId: String, val offset: Long, val data: String)

@Serializable
data class UploadReceived(val received: Long = 0)

@Serializable
data class UploadIdParams(val uploadId: String)

@Serializable
data class UploadEnded(val uploadId: String = "", val length: Long = 0)

/** A finished upload a send names; the host checks the length and type against what it holds. The file name is private: never logged. */
@Serializable
data class UploadRef(val uploadId: String, val fileName: String, val mimeType: String, val length: Long, val isVoiceNote: Boolean = false, val durationSeconds: Double? = null)

@Serializable
data class AttachmentSendParams(val clientOpId: String, val chatId: String, val upload: UploadRef, val caption: String? = null)

/** Photos sent as one message (a Messenger album): the host groups them only where the service does (IAttachmentBatchBackend). */
@Serializable
data class AttachmentBatchParams(val clientOpId: String, val chatId: String, val uploads: List<UploadRef>)

@Serializable
data class CanSendBatchParams(val chatId: String, val files: List<AttachmentMeta>)

@Serializable
data class AttachmentMeta(val fileName: String, val mimeType: String, val length: Long, val isVoiceNote: Boolean = false, val durationSeconds: Double? = null)

@Serializable
data class AttachmentFileParams(val chatId: String, val file: AttachmentMeta)

@Serializable
data class AttachmentCaptionSupport(val supported: Boolean = false, val maxLength: Int? = null)

/** UploadStore.MaxChunkBytes: the most one chunk carries. */
const val UPLOAD_CHUNK = 1024 * 1024

// Send later on the server (ProtocolMethods.Scheduled.cs): the server keeps the messages as host-written shared rows and fires them itself; a client changes
// them only through these four journaled commands, each on the rev of the row it drew.

/** [files] (protocol 37): finished uploads the create claims, which the server keeps until the message leaves its schedule. Null for words alone. */
@Serializable
data class ScheduledCreateParams(
    val clientOpId: String, val chatId: String, val text: String, val due: Iso, val replyToId: String? = null, val replyPreview: String? = null,
    val files: List<ScheduledUpload>? = null,
)

/** A file of a scheduled message as it is asked for: its finished upload, and a photo's size as measured here, so other devices draw its tile in shape. */
@Serializable
data class ScheduledUpload(val upload: UploadRef, val width: Int? = null, val height: Int? = null)

/** One photo or file a scheduled message carries (ScheduledFile): what describes it, never its bytes, which the server keeps. The name is private: never logged. */
@Serializable
data class ScheduledFile(
    val name: String = "", val mimeType: String = "", val length: Long = 0, val isVoiceNote: Boolean = false, val durationSeconds: Double? = null,
    val width: Int? = null, val height: Int? = null,
)

/** A file of a scheduled message and its place in the row's files, which names it to media.read. */
@Serializable
data class ScheduledPlacedFile(val place: Int = 0, val file: ScheduledFile = ScheduledFile())

/** How a scheduled message's file is named to media.read (ScheduledFiles.IdOf): by its place and the message's id, so it is read as any attachment. */
object ScheduledFiles {
    /** The most files one scheduled message carries: what one send takes. */
    const val MAX = 10
    const val PREFIX = "scheduled-file:"
    fun idOf(messageId: String, place: Int) = "$PREFIX$place:$messageId"
}

/** Edit, cancel or send now for the row [id] drawn at [ifRev]; 0 for a create whose outcome was never learned (the server closes that id for good). */
@Serializable
data class ScheduledCommandParams(val clientOpId: String, val id: String, val ifRev: Long)

/** outbox.dismiss: the server's record of the send [operationId] goes, for every device; one not written yet never will be. */
@Serializable
data class RefusedDismissParams(val clientOpId: String, val operationId: String)

/**
 * What scheduled.edit hands back for the composer: the words still to go, and (protocol 37) the files still to go by place. The server keeps nothing of a
 * message taken back, so their bytes are read before the edit is asked.
 */
@Serializable
data class ScheduledText(
    val chatId: String = "", val text: String = "", val due: Iso = Instant.EPOCH, val replyToId: String? = null, val replyPreview: String? = null,
    val files: List<ScheduledPlacedFile> = emptyList(),
)

/**
 * [status] is one of [ScheduledStatus]; a word a newer server adds is none of them. [textLost]: a done edit's answer as the server's journal kept it across a restart,
 * without its words: the server made the message and took it back, and what of it was still to go can't be told.
 */
@Serializable
data class ScheduledAnswer(
    val status: String = "", val id: String? = null, val rev: Long = 0, val message: String? = null, val text: ScheduledText? = null, val textLost: Boolean = false,
)

object ScheduledStatus {
    const val Done = "done"
    /** The row is not at the rev drawn (changed or gone elsewhere): nothing was done, and the replica redraws it. */
    const val Conflict = "conflict"
    /** On its way already: nothing can take it back. */
    const val AlreadySending = "already_sending"
    /** The server will not keep it, for [ScheduledAnswer.message] (written to be shown). */
    const val Refused = "refused"
    /** This create's id belonged to a message that has gone since (sent, cancelled, taken back): nothing was made, and never will be under it. */
    const val Retired = "retired"
    /** ScheduledIds.Of: the row a create makes is named after its operation id, so a lost answer is looked for in the replica. */
    fun idOf(operationId: String) = "host:scheduled:$operationId"
}

// Hermes (ProtocolMethods.Hermes.cs, protocol 31): New conversation, and the server's repeating prompts, Hermes threads only. Each is a journaled change,
// never sent again by itself when its answer is lost.

@Serializable
data class HermesChatParams(val clientOpId: String, val chatId: String)

/** An answer to the approval request [messageId] in a Hermes thread (protocol 32): [approve] runs the command once; false denies it. */
@Serializable
data class HermesApprovalParams(val clientOpId: String, val chatId: String, val messageId: String, val approve: Boolean)

/** How the request stands after the answer: one of [ApprovalState]. */
@Serializable
data class HermesApprovalAnswer(val state: String = "")

/** A new repeat: the prompt, the days (bit 0 Sunday) and the minute after midnight, in the server's own time zone. */
@Serializable
data class RepeatCreateParams(val clientOpId: String, val chatId: String, val text: String, val days: Int, val minute: Int)

@Serializable
data class RepeatCancelParams(val clientOpId: String, val id: String)

/** [status]: "done", or "refused" with [message], a sentence written to be shown (not a Hermes thread, too many, an empty prompt). */
@Serializable
data class RepeatAnswer(val status: String = "", val id: String? = null, val message: String? = null, val nextDue: Iso? = null)

object RepeatStatus {
    const val Done = "done"
    const val Refused = "refused"
    /** The most repeats the server keeps, and the longest prompt it takes (ServerRepeats). */
    const val MAX = 20
    const val MAX_TEXT = 2000
}

// New chat (IContactBackend, IGroupBackend, IFirstMessageStarter): finding people on an account, opening a conversation with one, Instagram's first
// message, and groups.

/** Somebody on an account. Private: shown in New chat and handed back to start a conversation, never logged. */
@Serializable
data class ContactPerson(
    val accountId: String = "",
    val id: String = "",
    val name: String = "",
    val username: String? = null,
    val phone: String? = null,
    val email: String? = null,
    val cannotMessage: Boolean = false,
    val isSelf: Boolean = false,
    val avatarUrl: String? = null,
)

/** [remoteSearch]: a search asks the service over the network (Messenger, Instagram), so it is asked sparingly (RemoteSearchRules). */
@Serializable
data class ContactOptions(val canSearch: Boolean = false, val canStart: Boolean = false, val description: String = "", val remoteSearch: Boolean = false)

@Serializable
data class GroupOptions(
    val allowed: Boolean = false, val reason: String = "", val minimum: Int = 2, val maximum: Int = 250,
    val nameAllowed: Boolean = false, val nameRequired: Boolean = false, val nameMinimum: Int = 0, val nameMaximum: Int = 1000,
) {
    /** Why these people and this name cannot make a group, in the PC's words (GroupOptions.Validate); null when they can. */
    fun refusal(people: List<ContactPerson>, accountId: String, title: String): String? = when {
        !allowed -> reason
        people.size < minimum || people.size > maximum -> "Select $minimum–$maximum participants."
        people.any { it.accountId != accountId || it.cannotMessage || it.isSelf || it.id.isBlank() } || people.map { it.id }.distinct().size != people.size ->
            "Choose different people you can message from this account."
        !nameAllowed && title.isNotEmpty() -> "This service doesn't let you name a group when you create it."
        nameRequired && title.isBlank() -> "Enter a group name."
        title.isNotEmpty() && (title.length < nameMinimum || title.length > nameMaximum) -> "Group names must be $nameMinimum–$nameMaximum characters."
        else -> null
    }
}

@Serializable data class AccountIdParams(val accountId: String)
@Serializable data class ContactsFindParams(val accountId: String, val query: String)
@Serializable data class FindDirectParams(val contacts: List<ContactPerson>)
@Serializable data class FindDirectResult(val chats: List<ChatSummary?> = emptyList())
@Serializable data class StartDirectParams(val clientOpId: String, val contact: ContactPerson, val allowInvite: Boolean)
@Serializable data class StartWithMessageParams(val clientOpId: String, val contact: ContactPerson, val text: String)
@Serializable data class GroupCreateParams(val clientOpId: String, val accountId: String, val people: List<ContactPerson>, val title: String)

// Typing (ITypingService): who is typing in a conversation arrives as `typing` frames on the feed, and this device's typing goes as typing.set.

/** [status]: what they are doing in place of typing, in a few words, where the service says (Hermes: the tool it is using); null is plain typing. */
@Serializable data class TypingParticipant(val userId: String = "", val displayName: String = "", val expiresAt: Iso = Instant.EPOCH, val status: String? = null)
@Serializable data class TypingUpdate(val chatId: String = "", val participants: List<TypingParticipant> = emptyList())
/** [admitted]: this device's own private-reading view lets the service be told (the PC's PrivateReadingGate); the host still decides by its own. */
@Serializable data class TypingSetParams(val chatId: String, val isTyping: Boolean, val admitted: Boolean = false)

// Pushes (ProtocolMethods.Push.cs): the server's Firebase settings, and this device's push address.

@Serializable data class PushApp(val `package`: String = "", val appId: String = "")
@Serializable data class PushOffer(val available: Boolean = false, val projectId: String? = null, val senderId: String? = null, val apiKey: String? = null, val apps: List<PushApp> = emptyList())
@Serializable data class PushRegisterParams(val token: String, val `package`: String, val publicKey: String, val auth: String, val backgroundSync: Boolean = false,
    /** The hourly heartbeat (protocol 36): a server below 36 skips it and sends none, so the phone keeps its deadline only on a server of 36 (ServerWatch). */
    val heartbeat: Boolean = false)

/**
 * What a push says once opened (PushNotifier's PushMessage): a new message, or a conversation read elsewhere. [whole]: [text] is the message's own words,
 * uncut, and it carries nothing else (false from a server that doesn't say).
 */
@Serializable
data class PushMessage(
    val v: Int = 1, val kind: String = "", val chatId: String = "", val messageId: String? = null, val title: String? = null, val group: Boolean = false,
    val sender: String? = null, val text: String? = null, val at: Iso? = null, val whole: Boolean = false,
    /** Someone is at a PC where Message Link shows them this message itself: shown without a sound. */
    val quiet: Boolean? = null,
    /** "missed" or "voicemail" for a call record, which has its own notification category; null for a message (and from a server that doesn't send it). */
    val callKind: String? = null,
)

// ---- The server's whole history (protocol 24) ----

/** [since]: the revision of the copy held of this conversation; none asks for its newest [limit] messages. */
/** [heldOnly] (protocol 34): answered only from a conversation the server already holds, refused otherwise; never read from the service. */
@Serializable data class HistorySyncParams(val chatId: String, val since: String? = null, val limit: Int? = null, val heldOnly: Boolean? = null)

/**
 * [reset]: [messages] are the conversation's newest and replace the copy; otherwise they are what changed after the revision asked from, and [removed] what
 * went. A changed message older than the oldest the copy holds is one not read yet: the copy leaves it.
 */
@Serializable data class HistorySyncResult(
    val revision: String = "", val reset: Boolean = false, val messages: List<ChatMessage> = emptyList(), val removed: List<String> = emptyList(),
    val moreOlder: Boolean = false, val complete: Boolean = false,
)

/** The messages before the copy's oldest, named by its time, sort key and id. */
/** [heldOnly] (protocol 33): only what the server holds, never read further from the service; [HistoryOlderResult.more] then says the server holds more. */
@Serializable data class HistoryOlderParams(
    val chatId: String, val beforeTimestamp: Iso, val beforeSortKey: String, val beforeId: String, val limit: Int? = null, val heldOnly: Boolean? = null,
)
@Serializable data class HistoryOlderResult(val messages: List<ChatMessage> = emptyList(), val more: Boolean = false, val complete: Boolean = false)

@Serializable data class HistoryChangesParams(val since: String? = null)
@Serializable data class HistoryChatRevision(val chatId: String = "", val revision: String = "")
@Serializable data class HistoryChangesResult(val revision: String = "", val reset: Boolean = false, val chats: List<HistoryChatRevision> = emptyList())

/**
 * One change to the server's copy of a conversation (the history event). A copy at [from] applies [messages] and [removed] and is then at [to]; any other
 * copy, or one told the change was [truncated] or a [reset], asks history.sync from what it holds.
 */
@Serializable data class HistoryChange(
    val chatId: String = "", val from: String = "", val to: String = "", val messages: List<ChatMessage> = emptyList(), val removed: List<String> = emptyList(),
    val reset: Boolean = false, val truncated: Boolean = false,
)

// ---- One ordered feed and the copy check (protocol 25) ----

/** [since]: the revision the list and the copies reached; none starts over. [page]: carries on a start-over that did not fit in one answer. */
@Serializable data class HistoryFeedParams(val since: String? = null, val page: String? = null, val limit: Int? = null)

/**
 * [reset] (a start-over's first answer): the list is replaced by the rows through every [next]. Otherwise [rows] replace those rows, [removedRows] leave the list
 * with their copies, and each of [changes] patches a copy that reached its `from` (WholeHistory.follows). Commit [revision] once all of it is in; [more] says to
 * ask again from it at once.
 */
@Serializable data class HistoryFeedResult(
    val revision: String = "", val reset: Boolean = false, val rows: List<ChatSummary> = emptyList(), val removedRows: List<String> = emptyList(),
    val changes: List<HistoryChange> = emptyList(), val more: Boolean = false, val next: String? = null,
)

/** A conversation's list row as the server keeps it now (the row event); no [row] for one that left the list. */
@Serializable data class HistoryRowChange(val chatId: String = "", val row: ChatSummary? = null)

/** A copy of one conversation by its fingerprint (HistoryDigest): the revision it reached, its oldest message, how many it holds. */
@Serializable data class HistoryCopyDigest(
    val chatId: String, val revision: String, val oldestTimestamp: Iso, val oldestSortKey: String, val oldestId: String, val count: Int, val digest: String,
)
@Serializable data class HistoryVerifyParams(val chats: List<HistoryCopyDigest>)
/** [outcome]: "same", "differ" (read the copy again), "behind" (it changed since the copy's revision) or "unknown". */
@Serializable data class HistoryCopyCheck(val chatId: String = "", val outcome: String = "", val count: Int = 0)
@Serializable data class HistoryVerifyResult(val chats: List<HistoryCopyCheck> = emptyList())
