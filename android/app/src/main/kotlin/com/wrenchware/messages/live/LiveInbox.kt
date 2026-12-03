package com.wrenchware.messages.live

import com.wrenchware.messages.model.Chat
import com.wrenchware.messages.model.Label
import com.wrenchware.messages.model.LabelColour
import com.wrenchware.messages.model.Member
import com.wrenchware.messages.model.Message
import com.wrenchware.messages.model.Picture
import com.wrenchware.messages.model.Service
import com.wrenchware.messages.model.Scheduled
import com.wrenchware.messages.model.Status
import com.wrenchware.messages.model.NotSent
import com.wrenchware.messages.model.SendNote
import com.wrenchware.messages.protocol.AccountIdParams
import com.wrenchware.messages.protocol.ChatAccount
import com.wrenchware.messages.protocol.ContactOptions
import com.wrenchware.messages.protocol.ContactPerson
import com.wrenchware.messages.protocol.ContactsFindParams
import com.wrenchware.messages.protocol.ErrorCodes
import com.wrenchware.messages.protocol.FindDirectParams
import com.wrenchware.messages.protocol.FindDirectResult
import com.wrenchware.messages.protocol.GroupCreateParams
import com.wrenchware.messages.protocol.GroupOptions
import com.wrenchware.messages.protocol.ScheduledAnswer
import com.wrenchware.messages.protocol.HermesApprovalAnswer
import com.wrenchware.messages.protocol.HermesApprovalParams
import com.wrenchware.messages.protocol.HermesChatParams
import com.wrenchware.messages.protocol.RepeatAnswer
import com.wrenchware.messages.protocol.RepeatCancelParams
import com.wrenchware.messages.protocol.RepeatCreateParams
import com.wrenchware.messages.protocol.RepeatStatus
import com.wrenchware.messages.protocol.StartDirectParams
import com.wrenchware.messages.protocol.StartWithMessageParams
import com.wrenchware.messages.protocol.TypingSetParams
import com.wrenchware.messages.protocol.TypingUpdate
import kotlinx.coroutines.sync.withLock
import kotlinx.serialization.builtins.ListSerializer
import com.wrenchware.messages.protocol.ScheduledCommandParams
import com.wrenchware.messages.protocol.RefusedDismissParams
import com.wrenchware.messages.protocol.ScheduledCreateParams
import com.wrenchware.messages.protocol.ScheduledFile
import java.time.LocalDateTime
import java.time.ZoneId
import com.wrenchware.messages.protocol.ChatIdParams
import com.wrenchware.messages.protocol.ChatMessage
import com.wrenchware.messages.protocol.ChatSetParams
import com.wrenchware.messages.protocol.ChatMutationParams
import com.wrenchware.messages.protocol.ChatSetting
import com.wrenchware.messages.protocol.ChatSummary
import com.wrenchware.messages.protocol.ChatsListParams
import com.wrenchware.messages.protocol.ChatsSyncParams
import com.wrenchware.messages.protocol.ChatsSyncResult
import com.wrenchware.messages.protocol.ClientStateParams
import com.wrenchware.messages.protocol.EventKinds
import com.wrenchware.messages.protocol.HistoryChange
import com.wrenchware.messages.protocol.HistoryOlderParams
import com.wrenchware.messages.protocol.HistoryOlderResult
import com.wrenchware.messages.protocol.HistoryCopyDigest
import com.wrenchware.messages.protocol.HistoryFeedParams
import com.wrenchware.messages.protocol.HistoryFeedResult
import com.wrenchware.messages.protocol.HistorySyncParams
import com.wrenchware.messages.protocol.HistoryVerifyParams
import com.wrenchware.messages.protocol.HistoryVerifyResult
import com.wrenchware.messages.protocol.HistorySyncResult
import com.wrenchware.messages.protocol.HostState
import com.wrenchware.messages.protocol.WHOLE_HISTORY
import com.wrenchware.messages.protocol.Link
import com.wrenchware.messages.protocol.MarkReadParams
import com.wrenchware.messages.protocol.MediaChunk
import com.wrenchware.messages.protocol.MessageActionOptions
import com.wrenchware.messages.protocol.MessageIdParams
import com.wrenchware.messages.protocol.MessagesPageParams
import com.wrenchware.messages.protocol.Methods
import com.wrenchware.messages.protocol.OpState
import com.wrenchware.messages.protocol.OpStatus
import com.wrenchware.messages.protocol.OutcomeUnknown
import com.wrenchware.messages.protocol.AttachmentCaptionSupport
import com.wrenchware.messages.protocol.AttachmentFileParams
import com.wrenchware.messages.protocol.AttachmentMeta
import com.wrenchware.messages.protocol.AttachmentSendParams
import com.wrenchware.messages.protocol.AttachmentBatchParams
import com.wrenchware.messages.protocol.CanSendBatchParams
import kotlinx.serialization.builtins.serializer
import com.wrenchware.messages.protocol.MessageAttachment
import com.wrenchware.messages.protocol.Page
import com.wrenchware.messages.protocol.UploadBeginParams
import com.wrenchware.messages.protocol.UploadBegun
import com.wrenchware.messages.protocol.UploadChunkParams
import com.wrenchware.messages.protocol.UploadEnded
import com.wrenchware.messages.protocol.UploadIdParams
import com.wrenchware.messages.protocol.UploadReceived
import com.wrenchware.messages.protocol.UploadRef
import com.wrenchware.messages.model.OutgoingFile
import com.wrenchware.messages.model.DraftReply
import com.wrenchware.messages.protocol.ProtocolSession
import com.wrenchware.messages.protocol.Opening
import com.wrenchware.messages.protocol.FeedPosition
import com.wrenchware.messages.protocol.ReactParams
import com.wrenchware.messages.protocol.RealtimeEvent
import com.wrenchware.messages.protocol.RealtimeKind
import com.wrenchware.messages.protocol.ReplyParams
import com.wrenchware.messages.protocol.DeleteParams
import com.wrenchware.messages.protocol.EditParams
import com.wrenchware.messages.protocol.SendPermission
import com.wrenchware.messages.protocol.SendReceipt
import com.wrenchware.messages.protocol.SendTextParams
import com.wrenchware.messages.protocol.ServerRefused
import com.wrenchware.messages.protocol.Needs
import com.wrenchware.messages.protocol.SessionEvent
import com.wrenchware.messages.protocol.SharedChange
import com.wrenchware.messages.protocol.SharedKeys
import com.wrenchware.messages.protocol.WireJson
import com.wrenchware.messages.protocol.paramsOf
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineExceptionHandler
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.joinAll
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.coroutines.sync.Semaphore
import kotlinx.coroutines.sync.withPermit
import kotlinx.coroutines.withContext
import java.time.Duration
import java.time.Instant
import java.util.UUID

/**
 * The inbox as the server has it: the conversations of every account, the open conversation's history, sends with their states, and
 * the shared rows that make merged conversations, labels, pins and drafts, read only for now. It does on the phone what the PC's list and conversation
 * view models do over the protocol (the reads it makes and when are theirs), and hands the screens [chats] in the shapes the design was built on.
 * Everything it holds is changed on one thread of its own, in order; the calls it makes suspend without holding that thread, and a caller on another
 * thread only starts work on it.
 */
@OptIn(ExperimentalCoroutinesApi::class)
/** This phone's push address, as the live inbox registers it with a server that offers pushes (push/PhonePushes.kt). */
interface PushAddress {
    val packageName: String
    suspend fun tokenFor(offer: com.wrenchware.messages.protocol.PushOffer): String?
    fun publicKey(): ByteArray
    fun auth(): ByteArray
    /** Firebase handing this app a new token (MessagingService.onNewToken): registered again at once. */
    val tokenChanges: kotlinx.coroutines.flow.Flow<Unit> get() = kotlinx.coroutines.flow.emptyFlow()
}

/** Where the inbox's connections go: the joined server (SavedServer), or the demo's made-up one in this process (sample/SampleServer). */
fun interface InboxServer {
    suspend fun connect(app: String): com.wrenchware.messages.protocol.Connection
}

class LiveInbox(
    parent: CoroutineScope, server: InboxServer, private val app: String, private val memory: InboxMemory? = null, private val log: (String) -> Unit = {},
    private val pushes: PushAddress? = null,
    /** Save contacts from your PC (protocol 29): serves what waits for this phone through the call it is given; a fixed word for the diary. */
    private val contacts: (suspend (suspend (String, kotlinx.serialization.json.JsonObject?) -> JsonElement) -> String)? = null,
    /** Read here (on screen, or by name): the conversation or merge, with what the merge holds as this inbox knows it, whose notifications go. */
    private val readOnPhone: (String, com.wrenchware.messages.push.Merges) -> Unit = { _, _ -> },
    /** How each connection the session tried to open went: null when it opened, otherwise why not (the Tailscale nudge counts these). */
    private val opened: suspend (Throwable?) -> Unit = {},
    // Android's on the phone; a check's own, as the PC's JVM answers 0 for Android's and so never spaces anything.
    private val typingClock: () -> Long = { android.os.SystemClock.elapsedRealtime() },
    /** Whether the server sends this phone its hourly heartbeat (protocol 36), as each connection's registration finds: the phone keeps a deadline on it (ServerWatch). */
    private val heartbeats: (Boolean) -> Unit = {},
) {
    private val job = SupervisorJob(parent.coroutineContext[Job])
    // Something this did not expect is written down by its kind and the rest goes on, rather than taking the app with it.
    private val failures = CoroutineExceptionHandler { _, e -> log("live failed type=${e.javaClass.simpleName}") }
    private val confined = Dispatchers.Default.limitedParallelism(1)
    private val scope = CoroutineScope(job + confined + failures)
    /** Where the kept list's feed stood (Remembered.feed), once its head is read: the session resumes there. */
    private val keptPosition = kotlinx.coroutines.CompletableDeferred<FeedPosition?>()
    private val recalledList = kotlinx.coroutines.CompletableDeferred<Unit>()
    val session = ProtocolSession(CoroutineScope(job + Dispatchers.IO + failures), typing = true, log = log, resume = { keptPosition.await() }) {
        val connection = try {
            server.connect(app)
        } catch (e: Exception) {
            if (e !is kotlinx.coroutines.CancellationException) runCatching { opened(e) }
            throw e
        }
        runCatching { opened(null) }
        connection
    }
    private val replica = Replica(session)
    private val noticeFlow = MutableSharedFlow<String>(extraBufferCapacity = 8)
    /** Words for the person about a change that did not go as asked ("Changed on another device."). */
    val notices: SharedFlow<String> = noticeFlow
    private val writer = SharedWriter(session, replica, scope, log, { noticeFlow.tryEmit(it) }, ::keepPending)
    private val threadCopy = ThreadCopy(memory, scope, log)

    private val summaries = RowList()
    /** A sent message, shown under the id its pending copy had (keyed by the receipt's id), so its row does not jump when the server's copy replaces it. */
    private val aliases = HashMap<String, String>()
    /** The other way: the id a row is shown under, to the server's own id of its message, for an action on it. */
    private val shownAs = HashMap<String, String>()
    /** What the phone shows as read and what each service was told (ReadState), through the session and the shared rows. */
    private val reads = ReadState(
        object : ReadService {
            override suspend fun canMarkRead(chatId: String) = session.read(Methods.ChatsCanMarkRead, paramsOf(ChatIdParams(chatId))).toString().toBoolean()
            override suspend fun markRead(chatId: String, messageId: String, explicit: Boolean, wanted: () -> Boolean) =
                session.markRead(paramsOf(MarkReadParams(chatId, messageId, admitted = true, explicit = explicit)), wanted)
        },
        object : ReadRows {
            override fun set(key: String, value: JsonElement?) = writer.set(key, value)
            override fun change(key: String, make: (JsonElement?) -> JsonElement?) = writer.change(key, make = make)
            override fun flush() { scope.launch { writer.flush() } }
        },
        object : ReadHost {
            override fun redraw(ids: List<String>) = publish(ids, "read")
            override fun redrawAll() = publish("read")
            override suspend fun refresh(chatId: String) = refreshChat(chatId)
            override fun row(chatId: String) = summaries[chatId]
            override fun onScreen(chatId: String) = isVisible(chatId)
            override suspend fun readOnScreen() { visible?.let { open -> markReadNow(open, explicit = false, stillLooking(open)) } }
        },
        scope, log,
    )
    /** Which services wait on the user to sign in again (SignInWaits). */
    private val signIns = SignInWaits()
    /** Whether each merge's route waits on its look-back. */
    private val routeLooks = RouteLooks()
    /** Why a conversation does not take a message now, in its provider's words (chats.sendPermission), by its id. */
    private val blocked = HashMap<String, String>()
    /** Each conversation's draft (Drafts), over the shared writer and the replica. */
    private val drafts = Drafts(
        object : DraftWriter {
            override fun row(key: String) = replica[key]
            override fun set(key: String, value: JsonElement?) = writer.set(key, value)
            override fun pending(key: String) = writer.pending(key)
            override fun refused(key: String) = writer.refused(key)
            override suspend fun flush() = writer.flush()
        },
        object : DraftHost {
            override val profile get() = this@LiveInbox.profile
            override val messengerScope get() = this@LiveInbox.messengerScope
            override fun view() = shared()
            override fun membersOf(id: String) = this@LiveInbox.membersOf(id)
            override fun filingRoute(mergeId: String) = this@LiveInbox.filingRoute(mergeId)
            override fun held(chatId: String) = heldMessages(chatId)
            override fun shownId(real: String) = aliases[real] ?: real
            override fun realOf(shown: String) = this@LiveInbox.realOf(shown)
            override fun redraw(id: String) = publishDraft(id)
            override fun redrawAll() = publish("draft")
            // A local wait, only while words are waiting to go back: nothing is asked of the server by it.
            override suspend fun ready() { while (profile == null || !summaries.listedOnce || !pendingReady) delay(500) }
            // The queue of shared writes on the phone now, rather than when its writer next runs.
            override suspend fun keepWrites(): Boolean {
                val queue = keptQueue ?: return true
                if (!pendingReady) return false
                return queue.now(writer.keep())
            }
        },
        scope,
    )
    private var profile: String? = null
    private var messengerScope: String? = null
    /** Each account's one-way scope, which its saved messages are filed under (HostIdentity.SavedScopes): account id to scope. */
    private var savedScopes: Map<String, String> = emptyMap()
    private var visible: String? = null
    private var foreground = true
    /** The provider conversations open on screen with the app in front, for Firebase's thread to read ([onScreen]); empty otherwise. */
    @Volatile private var looking: Set<String> = emptySet()
    // Called on this inbox's own thread whenever [visible] or [foreground] changes.
    private fun lookingChanged() { looking = if (foreground) visible?.let { membersOf(it).toSet() }.orEmpty() else emptySet() }

    /**
     * Whether [chatId] is open on screen with the app in front: its push is not shown. The server sends none to a phone in front, but one reconnecting or
     * just back in front can still be sent one, which would stay in the shade after the message was read on screen.
     */
    fun onScreen(chatId: String) = chatId in looking
    // A minute's publish skipped while the app was away (start).
    private var timerOwed = false
    private var stated: ClientStateParams? = null

    private val published = MutableStateFlow<List<Chat>>(emptyList())
    val chats: StateFlow<List<Chat>> = published.asStateFlow()

    val historySearch = HistorySearch { params ->
        val began = System.nanoTime()
        try {
            session.read("search.query", paramsOf(params), Page.serializer(com.wrenchware.messages.protocol.SearchHit.serializer())).also {
                log("live search source=${if (params.source == "kept") "kept" else "archive"} hits=${it.items.size} more=${it.hasMore} took_ms=${(System.nanoTime() - began) / 1_000_000}")
            }
        } catch (e: CancellationException) { throw e }
        catch (e: Exception) { log("live search failed type=${e.javaClass.simpleName}"); throw e }
    }

    /** Only called by Open conversation on a result; finding or reading a result never opens or marks its conversation read. */
    fun showSearchConversation(chat: ChatSummary) = scope.launch {
        summaries.changedHere(chat.id, summaries[chat.id] ?: chat)
        started += chat.id
        publish("search")
    }
    // What publishing the list costs, for reading on a phone (fixed-format, counts and milliseconds only).
    private val publishTimes = Timings("publish", log)
    private val publishOneTimes = Timings("publish_one", log)
    private val savedState = MutableStateFlow(com.wrenchware.messages.model.SavedList())
    /** The messages starred here or on the PC (its Saved Messages), as the shared rows hold them. */
    val saved: StateFlow<com.wrenchware.messages.model.SavedList> = savedState.asStateFlow()
    val link: StateFlow<Link> = session.status
    private val loadingState = MutableStateFlow(true)
    /** Until the first list arrives. */
    val loading: StateFlow<Boolean> = loadingState.asStateFlow()
    private val readyState = MutableStateFlow(false)
    /** The kept list has been read (its head at least), or there is none: what Android's splash waits on as the app opens (MainActivity). */
    val ready: StateFlow<Boolean> = readyState.asStateFlow()

    /** The messages the last history change of each conversation carried, for its realtime event that follows (what arrived). */
    private val lastChange = HashMap<String, List<ChatMessage>>()

    /** Files going out (OutgoingFiles): their plan, the answers asked while they are picked, their upload and each piece's send, through the session. */
    private val outgoing = OutgoingFiles(
        object : FilePort {
            override suspend fun connectedBy(by: Instant) = session.connectedBy(by)
            override suspend fun permission(chatId: String, file: AttachmentMeta, by: Instant?) =
                session.read(Methods.AttachmentsFilePermission, paramsOf(AttachmentFileParams(chatId, file)), SendPermission.serializer(), by)
            override suspend fun captionSupport(chatId: String, file: AttachmentMeta) =
                session.read(Methods.AttachmentsCaptionSupport, paramsOf(AttachmentFileParams(chatId, file)), AttachmentCaptionSupport.serializer())
            override suspend fun canSendBatch(chatId: String, files: List<AttachmentMeta>) =
                session.read(Methods.AttachmentsCanSendBatch, paramsOf(CanSendBatchParams(chatId, files)), Boolean.serializer())
            override suspend fun begin(params: UploadBeginParams, by: Instant) = session.read(Methods.MediaUploadBegin, paramsOf(params), UploadBegun.serializer(), by)
            override suspend fun chunk(params: UploadChunkParams, by: Instant) = session.read(Methods.MediaUploadChunk, paramsOf(params), UploadReceived.serializer(), by)
            override suspend fun end(uploadId: String, by: Instant) = session.read(Methods.MediaUploadEnd, paramsOf(UploadIdParams(uploadId)), UploadEnded.serializer(), by)
            override suspend fun abort(uploadId: String) {
                session.read(Methods.MediaUploadAbort, paramsOf(UploadIdParams(uploadId)), connectBy = Instant.now().plusSeconds(30))
            }
            override suspend fun send(params: AttachmentSendParams, by: Instant, leaving: suspend () -> Unit) =
                session.change(params.clientOpId, Methods.AttachmentsSend, paramsOf(params), SendReceipt.serializer(), by) { leaving() }
            override suspend fun sendAlbum(params: AttachmentBatchParams, by: Instant, leaving: suspend () -> Unit) =
                session.change(params.clientOpId, Methods.AttachmentsSendBatch, paramsOf(params), SendReceipt.serializer(), by) { leaving() }
        },
        log,
    )

    /** Each send from Send until it is settled (Sends), through the session, the kept sends and this inbox's drafts and rows. */
    private val lifecycle = Sends(
        object : SendPort {
            override suspend fun sendText(send: PendingSend, leaving: suspend () -> Unit): SendReceipt {
                val (operationId, chatId, text) = Triple(send.operationId, send.chatId, send.text)
                return if (send.replyTo != null) session.change(operationId, Methods.MessagesReply, paramsOf(ReplyParams(operationId, chatId, send.replyTo, text)), SendReceipt.serializer(), send.deadline) { leaving() }
                else session.change(operationId, Methods.MessagesSend, paramsOf(SendTextParams(operationId, chatId, text)), SendReceipt.serializer(), send.deadline) { leaving() }
            }
            override suspend fun status(operationId: String) = session.status(operationId)
            override suspend fun dismiss(ask: String, operationId: String, by: Instant) {
                session.change(ask, Methods.RefusedDismiss, paramsOf(RefusedDismissParams(ask, operationId)), kotlinx.serialization.json.JsonElement.serializer(), by)
            }
        },
        outgoing,
        object : SendHost {
            override fun publish(ids: List<String>, why: String) = this@LiveInbox.publish(ids, why)
            override fun publishAll(why: String) = this@LiveInbox.publish(why)
            override fun notice(words: String) { noticeFlow.tryEmit(words) }
            override fun outgoingHeld(chatId: String) = this@LiveInbox.outgoingHeld(chatId)
            override fun alias(id: String, local: String) { aliases[id] = local }
            override fun shownId(real: String) = aliases[real] ?: real
            override fun forgetPictures(send: PendingSend) = pixels.forget(send)
            override fun holdPictures(send: PendingSend) {
                send.file?.let { pixels.hold(send.localId, it) }
                send.album?.forEach { (key, file) -> pixels.hold(key, file) }
            }
            override fun shelve(send: PendingSend, source: ShelvedFile) = pixels.shelve(send.localId, source)
            override fun matched(send: PendingSend, match: OutboxMatch) = pixels.matched(send, match)
            override suspend fun lookUp(chatId: String, ids: List<String>): Boolean {
                val found = ids.mapNotNull { id -> if (threadCopy.messagesOf(chatId)?.any { it.id == id || it.pendingId == id } == true) null else resolve(chatId, id) }
                if (found.isEmpty() && ids.size == 1) return false
                found.forEach { message -> threadCopy.edit(chatId) { Pages.with(it, message, order) } }
                refreshChat(chatId)
                this@LiveInbox.publish(listOf(chatId), "send")
                return true
            }
        },
        drafts, memory, scope, log,
    )
    private val pending get() = lifecycle.pending

    /** How long a send waits for a connection (the wait the PC's and the server's scheduled sends allow), past which it is not sent, rather than sent however late. */
    internal var sendWaitMillis by lifecycle::sendWaitMillis
    internal var confirmationMillis by lifecycle::confirmationMillis

    /** Takes a send still showing May not have sent, a file or album that certainly did not, or one Not confirmed yet, off this phone (Sends.dismissSend). */
    fun dismissSend(localId: String) = lifecycle.dismissSend(localId)

    /** Retry on a Not sent row, once per tap (Sends.retrySend). */
    fun retrySend(localId: String) = lifecycle.retrySend(localId)

    /** Edit on a refused text's row: its words back in its conversation's draft (Sends.editNotSent). */
    fun editNotSent(localId: String) = lifecycle.editNotSent(localId)

    /** The banner's Dismiss: the server's records it showed go, for every device (Sends.dismissSendNotes). */
    fun dismissSendNotes(operationIds: List<String>) = lifecycle.dismissSendNotes(operationIds)

    // The outgoing rows a conversation holds now, none of which a send pressed now can be the copy of.
    private fun outgoingHeld(chatId: String): Set<String> =
        (threadCopy.messagesOf(chatId).orEmpty() +listOfNotNull(summaries[chatId]?.preview)).filter { it.isOutgoing }.takeLast(KNOWN_OUTGOING).mapTo(HashSet()) { it.id }

    /** The phone's own pixels for what it sends, and the pictures read from the server (OwnPixels). */
    private val pixels = OwnPixels({ session.read(Methods.MediaRead, paramsOf(it), MediaChunk.serializer()) }, log)

    private val firesScheduled = MutableStateFlow(false)
    /** The server keeps and sends Send later itself (its state's limits); until it says so, nothing is offered. */
    val canSchedule: StateFlow<Boolean> = firesScheduled.asStateFlow()

    private val keepsScheduledFiles = MutableStateFlow(false)
    /**
     * Send later takes photos and files too: the server keeps Send later and spoke protocol 37 on the last connection. Below it the composer keeps files for
     * a send now, since an older server would keep only the words.
     */
    val canScheduleFiles: StateFlow<Boolean> = keepsScheduledFiles.asStateFlow()

    private val keepsRepeats = MutableStateFlow(false)
    /** The server keeps and sends repeating prompts in Hermes threads (its limits' repeats); until it says so, none are offered. */
    val canRepeat: StateFlow<Boolean> = keepsRepeats.asStateFlow()

    /** Send later's stand-ins and its commands on the server's rows (SendLater), through the session, the kept stand-ins and this inbox's drafts and pixels. */
    private val sendLater = SendLater(
        object : SendLaterPort {
            override suspend fun create(params: ScheduledCreateParams) = session.change(params.clientOpId, Methods.ScheduledCreate, paramsOf(params),
                ScheduledAnswer.serializer(),
                // Files only on a connection of 37 or later, judged on the one it goes on: an older server would keep the words alone and answer done.
                needs = if (params.files == null) null else Needs(com.wrenchware.messages.protocol.SCHEDULED_FILES, SCHEDULED_FILES_OLD_SERVER))
            override suspend fun command(method: String, params: ScheduledCommandParams) =
                session.change(params.clientOpId, method, paramsOf(params), ScheduledAnswer.serializer())
            override suspend fun status(operationId: String) = session.status(operationId)
            override suspend fun upload(file: OutgoingFile): UploadRef {
                var by = Instant.now().plusMillis(sendWaitMillis)
                return outgoing.upload(file, { by }) { by = Instant.now().plusMillis(sendWaitMillis) }
            }
            override suspend fun readWhole(attachment: MessageAttachment) = pixels.readWhole(attachment)
        },
        object : SendLaterHost {
            override fun publish(why: String) = this@LiveInbox.publish(why)
            override fun notice(words: String) { noticeFlow.tryEmit(words) }
            override fun clearDraft(listId: String) = drafts.clear(listId)
            override suspend fun wordsBack(back: LaterWords, notice: String?, reason: String?) =
                lifecycle.notScheduled(back, back.reply?.let { realOf(it.messageId) }, notice, reason)
            override suspend fun filesBack(back: LaterFiles, reason: String?) = lifecycle.filesNotScheduled(back, reason)
            override fun hold(key: String, file: OutgoingFile) = pixels.hold(key, file)
            override fun release(key: String, file: OutgoingFile) = pixels.release(key, file)
            override fun bytesOf(key: String) = pixels.bytesOf(key)
            override fun posterOf(key: String, video: ByteArray) = pixels.posterOf(key, video)
            override fun row(rowId: String) = shared().scheduled.firstOrNull { it.second.id == rowId }?.second
            override fun rev(rowId: String) = profile?.let { replica.rev(SharedKeys.keyOf(it, SharedKeys.Scheduled, rowId)) } ?: 0
            override fun shownId(real: String) = aliases[real] ?: real
        },
        memory, scope, log,
    )

    // Whether the server is reachable, as far as a merge's look-back goes (RouteLooks): not once it waits to be reached again or refuses this phone, and again
    // once connected. Connecting changes nothing: a retry between waits would flash the field's words each time. Kept by start()'s watch, on the confined scope.
    private var reachable = true

    fun start() {
        // The last list the phone had shows at once; the server's, which waits on Google Messages for its first page, replaces it as it comes.
        scope.launch { lifecycle.recallSends() }
        scope.launch(start = CoroutineStart.UNDISPATCHED) { recall() }
        // Collecting before the session starts: an event emitted with nobody collecting is gone, the first subscription's among them.
        scope.launch(start = CoroutineStart.UNDISPATCHED) {
            try { session.events.collect { handle(it) } }
            catch (e: Throwable) { log("live feed ended type=${e.javaClass.simpleName}"); throw e }
        }
        pushes?.let { address -> scope.launch { address.tokenChanges.collect { pushRegistered = false; registerPush() } } }
        // A merge open while the server stops or starts being reachable: whether its route can still be looked for (RouteLooks) is drawn again, so an
        // opening that waits on the connection asks the person to choose rather than holding Send with no word.
        scope.launch {
            session.status.collect { link ->
                val now = when (link) { is Link.Connected -> true; is Link.Waiting, is Link.Refused -> false; Link.Connecting -> reachable }
                if (now == reachable) return@collect
                reachable = now
                visible?.takeIf(::isMerge)?.let { publish(listOf(it), "route_link") }
            }
        }
        // The whole list once a minute: a snooze or a timed mute that has run out lifts by itself. Rows that come out the same are handed back as
        // they were, so nothing redraws for it. Not while the app is away: nobody sees the list, and on a phone each one can take half a second,
        // once a minute all day. Coming back draws the one it missed.
        scope.launch { while (true) { delay(60_000); if (foreground) publish("timer") else timerOwed = true } }
        session.start()
    }

    /** Lets go of the connection, keeping what is held: the app went to the background. [SessionEvent.Subscribed] brings it up to date again. */
    fun stop() {
        keep()
        session.stop()
    }

    /** Keeps the list as it is now (InboxCache): the app is leaving the screen, and Android may end it without another word. */
    fun keep() {
        // Drafts first, so the writes' queue kept below holds them: words held for a merge's route were in memory alone.
        scope.launch { drafts.keepAll() }
        scope.launch { remember() }
        scope.launch { threadCopy.keepAll() }
        // What publishing cost since the last line, said now: the app may not run again soon.
        scope.launch { publishTimes.flush(published.value.size); publishOneTimes.flush(published.value.size) }
    }

    // The head first (what the screen shows), then the whole copy its revision belongs to. Anything the feed changed while either was read stays newer;
    // once a whole list has come from the server nothing kept goes back in (it could be a conversation since deleted).
    private suspend fun recall() {
        // Nothing kept to read back, the shared writes' queue among it: words can go back to a draft (DraftHost.ready) without waiting for it.
        val kept = memory ?: run {
            readyState.value = true; summaries.recalled(); keptPosition.complete(null); recalledList.complete(Unit); pendingReady = true; return
        }
        val clock = System.nanoTime()
        try {
            val head = withContext(Dispatchers.IO) { kept.readHead() }
            if (head != null) {
                fill(head, whole = false)
                resumeFrom(head)
                readyState.value = true
                log("live recalled head=${head.chats.size} ms=${(System.nanoTime() - clock) / 1_000_000}")
            }
            // No head (a copy kept without one): the splash waits for the whole copy instead, still within its bound.
            // A process can end after replacing the whole file but before replacing its head. Only the whole copy belongs to this revision
            // (RowList.recall).
            val whole = withContext(Dispatchers.IO) { kept.read() }
            if (whole != null) fill(whole, whole = true)
            if (head == null) whole?.let { resumeFrom(it) }
            summaries.recalled()
            readyState.value = true
            if (whole != null) log("live recalled rows=${whole.chats.size} ms=${(System.nanoTime() - clock) / 1_000_000}")
        } finally {
            // Nothing kept, or nothing readable: the feed starts over.
            keptPosition.complete(null)
            summaries.recalled()
            recalledList.complete(Unit)
        }
        // Changes made here that the server had not confirmed when the app last ended go out on the first connection; a row changed since takes the
        // newer word (SharedWriter.restore).
        val unsent = withContext(Dispatchers.IO) { kept.readPending() }
        val since = writer.keep()
        if (unsent.isNotEmpty()) {
            writer.restore(ReadState.privateReadingKept(unsent.filter { old -> since.none { it.opId == old.opId } }, profile))
            log("live restored writes=${unsent.size}")
            publish("recall")
            // The first connection may have come already; sending waits for one otherwise.
            scope.launch { writer.flush() }
        }
        pendingReady = true
        returnReplies()
        keepPending(writer.keep())
        sendLater.recall()
    }

    // Kept as the queue changes, off this thread (KeptQueue); nothing is written before the previous run's list has been read back, which an early
    // change (a conversation opened at launch) would otherwise overwrite.
    private var pendingReady = false
    private val keptQueue = memory?.let { store -> KeptQueue(scope, Dispatchers.IO, store::writePending) }

    private fun keepPending(kept: List<SharedWriter.Kept>) {
        if (pendingReady) keptQueue?.later(kept)
    }

    // Where the kept rows stood in the server's feed, and what was still owed a read then: the session resumes from there, and the catch-up reads those.
    // The head is written last (InboxCache.write), so a copy cut off between the two never resumes past what its rows hold.
    private fun resumeFrom(remembered: Remembered) {
        summaries.resume(remembered)
        keptPosition.complete(remembered.feed)
    }

    private fun fill(remembered: Remembered, whole: Boolean) {
        if (!summaries.recall(remembered, whole)) return
        replica.seed(remembered.shared, remembered.position, remembered.revs)
        profile = profile ?: remembered.profile
        messengerScope = messengerScope ?: remembered.messengerScope
        if (savedScopes.isEmpty()) savedScopes = remembered.savedScopes
        if (summaries.isNotEmpty()) loadingState.value = false
        publish("recall")
    }

    private suspend fun remember() {
        val kept = memory ?: return
        // The replay's reads under way are owed too, should the app end before they are back.
        val list = summaries.toKeep(replayed.keys) ?: return
        val remembered = Remembered(list.rows, replica.serverSnapshot(), replica.held, profile, messengerScope, replica.revsSnapshot(),
            feed = list.feed, owed = list.owed, savedScopes = savedScopes, listRevision = list.revision)
        withContext(Dispatchers.IO) { runCatching { kept.write(remembered) }.onFailure { log("live remember failed type=${it.javaClass.simpleName}") } }
    }

    /** Ends this inbox for good (the server was forgotten): the connection, everything waiting, and what it holds. */
    fun close() {
        session.stop()
        job.cancel()
    }

    // ---- Pushes while not connected: the app's process is alive, its screens away or just opening ----

    /** Whether the feed is live now, so a push's message is already on its way here by it. */
    val connected get() = session.status.value is Link.Connected

    /** Whether the open connection is waiting on a quick answer with nothing heard from the server (ProtocolSession.stalledNow): the dot's to show. */
    fun linkStalled() = session.stalledNow()

    /**
     * A push for this phone (Pushes.handle): its message becomes its conversation's newest at once, and joins its messages when it is whole, as the server's
     * own copy will by the same id when the feed resumes; a conversation read elsewhere is no longer unread here. Nothing while connected: the feed has it.
     */
    fun pushed(push: com.wrenchware.messages.protocol.PushMessage) = scope.launch {
        if (connected) return@launch
        val chat = summaries[push.chatId] ?: return@launch
        when (push.kind) {
            "message" -> {
                val message = Pushed.messageOf(push, chat) ?: return@launch
                Pushed.rowWith(chat, message)?.let { summaries.changedHere(chat.id, it) }
                if (push.whole) putFetched(chat.id, message)
                log("push kept kind=message whole=${push.whole} live=true")
            }
            "read" -> Pushed.rowRead(chat)?.let { summaries.changedHere(chat.id, it) }
        }
        publish("push")
        keep()
    }

    /** A message and its conversation's row read by a push's own short connection (PushCatchUp): the server's copies, in place of the push's. */
    fun fetched(chat: ChatSummary, message: ChatMessage) = scope.launch {
        if (connected) return@launch
        summaries.changedHere(chat.id, chat)
        putFetched(chat.id, message)
        publish("catch_up")
        keep()
    }

    // Into the conversation held, or the copy kept on the phone when it is not held.
    private suspend fun putFetched(chatId: String, message: ChatMessage) = threadCopy.pushed(chatId, message)

    // ---- The feed ----

    /**
     * A background push's version of the inbox (PushTarget): what it reads goes in only where nothing here changed since. Asked once as each push's read
     * begins ([RowList.pushRead]).
     */
    internal suspend fun pushReadVersion(): Long = withContext(confined) { summaries.pushRead() }

    /** Where the one feed stands here, for a push's catch-up to read on from (PushTarget). */
    internal suspend fun feedRevision(): String? = withContext(confined) { summaries.revision }

    /** What a push's catch-up reads [chatId] from, ahead of its opening (PushTarget): the revision held or kept here, null for its newest. */
    internal suspend fun aheadSince(chatId: String): String? = withContext(confined) { threadCopy.aheadSince(chatId) }

    /** A push's read of [chatId] from [since] into what is held or kept, so opening it from the notification draws it whole (ThreadCopy.readAhead). */
    internal suspend fun readAhead(chatId: String, since: String?, result: HistorySyncResult): Boolean = withContext(confined) {
        threadCopy.readAhead(chatId, since, result).also { taken -> if (taken && threadCopy.holds(chatId)) publish(listOf(chatId), "push_ahead") }
    }

    /**
     * One answer of the one feed, read by a push's own short connection (protocol 25) from [since]: its rows into the list and its changes into the copies held
     * or kept, as the screens' own read takes them ([takeFeed]). [done] carries the revision reached once every answer of that read is in, and with a
     * start-over the rows it listed (any other row left the list). Nothing while the screens are in front with their own feed, nor once the list has moved
     * from [since] (the screens read on themselves); and a read one of whose answers was not taken commits nothing.
     */
    internal fun fedByPush(result: HistoryFeedResult, version: Long, since: String?, done: Pair<String, Set<String>?>? = null) = scope.launch {
        if (connected && foreground || summaries.revision != since) {
            summaries.pushSkipped(since, last = done != null)
            return@launch log("live catch-up feed not taken reason=${if (summaries.revision != since) "moved" else "front"}")
        }
        takeFeed(result, version)
        done?.let { (revision, listed) -> summaries.pushDone(since, revision, listed, version, ::forgetCopy) }
        publish("catch_up")
        remember()
    }

    private suspend fun handle(event: SessionEvent) {
        log(when (event) {
            is SessionEvent.Subscribed -> "live subscribed resync=${event.resync}"
            is SessionEvent.Event -> "live event kind=${event.frame.kind} seq=${event.frame.seq}"
            SessionEvent.Lost -> "live lost"
        })
        eventScope = null
        try {
            when (event) {
                is SessionEvent.Subscribed -> {
                    resyncCovered = event.resync
                    // The push address again on every connection: the server may have dropped it (a token Firebase said was gone), and it costs one call.
                    pushRegistered = false
                    // Save contacts from your PC said again, and what waited while the phone was away answered.
                    serveContacts("connected")
                    // Resumed, the server replays what was missed and the replay's own reads bring it in; only what a replay cannot cover is read
                    // again: the list's newest page (a row whose read was cut off with the last connection), the open conversation, and any
                    // conversation whose read failed. Started over (or a whole read still owed), everything is read again.
                    if (event.resync || summaries.wholeOwed) {
                        replayed.clear()
                        replayHead = 0
                        replayBegan = 0L
                        refresh(RowList.Read.Whole)
                    } else {
                        replayHead = event.head
                        replayBegan = System.nanoTime()
                        // A replay that runs past the quiet time is drawn then, whatever comes next.
                        val began = replayBegan
                        scope.launch { delay(REPLAY_QUIET_MS); if (replayBegan == began) publish("catch_up") }
                        replayEvents = 0
                        refresh(RowList.Read.Newest)
                        if (summaries.reached(event.head)) caughtUp()
                    }
                    stated = null
                    stateClient()
                    retryOlder()
                    // Owed dismissals of refused sends dealt with here, once the server can be asked again.
                    lifecycle.owedAgain(); lifecycle.dismissOwed(shared(), replica.version)
                    for (send in pending.filter { it.status == Status.Unknown }) scope.launch { lifecycle.settle(send) }
                    // What was changed here and not yet confirmed goes now: under its own id, so a put whose answer was lost is not made twice.
                    scope.launch { writer.resume() }
                }
                is SessionEvent.Event -> {
                    val covered = resyncCovered && event.frame.kind == EventKinds.Resync
                    resyncCovered = false
                    if (!covered) frame(event.frame)
                    // Acted on: the next run of the app resumes after it (Remembered.feed).
                    if (event.frame.seq > 0) summaries.acted(FeedPosition(event.frame.epoch, event.frame.seq))
                    if (replayHead > 0 && event.frame.seq > 0) {
                        replayEvents++
                        if (event.frame.seq >= replayHead) caughtUp()
                    }
                }
                // The host's typing.canSend stands across a lost connection: a resumed feed brings no State, and cleared here typing stopped for good.
                SessionEvent.Lost -> {}
            }
        } catch (e: java.io.IOException) {
            // The connection went while this was read, and the event may be half done: everything is read again, after a read under way or at the next
            // connection, and no position is kept until then.
            summaries.cutOff()
            eventScope = null
        } catch (e: ServerRefused) {
            // One read refused; the rest of the feed goes on.
            eventScope = null
        } catch (e: kotlinx.serialization.SerializationException) {
            log("live frame unreadable")
            eventScope = null
        }
        // An event about one conversation's messages, row or typing redraws only its row; anything else, or an event cut short, the whole list.
        val only = eventScope
        eventScope = null
        // A replay is shown as one change when it is through (caughtUp), not event by event: drafts saved at the PC while someone typed come back a
        // fifth of a second apart, and each would redraw the list. A replay still going after REPLAY_QUIET_MS shows where it stands, so a long one
        // never looks frozen.
        if (holding()) return
        // Why, for the diary's lines: someone typing and the shared rows apart from the rest of the feed, and a connection made or
        // lost apart from what it carries.
        val why = when (event) {
            is SessionEvent.Subscribed -> "subscribed"
            SessionEvent.Lost -> "lost"
            is SessionEvent.Event -> when (event.frame.kind) {
                EventKinds.Typing -> "typing"
                EventKinds.Shared -> "shared"
                else -> "event"
            }
        }
        if (only != null) publishSoon(only, why) else publish(why)
    }

    // Rows live events changed, drawn together at most once a frame (publishSoon); a whole-list publish draws them meanwhile.
    private val owedRows = LinkedHashSet<String>()
    private var owedWhy = "event"
    private var owedPublish: Job? = null

    /**
     * The rows of [ids], drawn with the others changed within the same frame: a burst of one conversation's events (a Hermes run's steps, a service's
     * receipts and edits) would otherwise publish, and draw the open thread again, once for each.
     */
    private fun publishSoon(ids: List<String>, why: String) {
        owedRows += ids
        owedWhy = why
        if (owedPublish?.isActive == true) return
        owedPublish = scope.launch {
            delay(FRAME_MS)
            if (owedRows.isEmpty()) return@launch
            val rows = owedRows.toList()
            owedRows.clear()
            publish(rows, owedWhy)
        }
    }

    /** When the replay under way began (System.nanoTime), until it and its reads are through (caughtUp); 0 when none is. */
    private var replayBegan = 0L

    // Whether redraws wait for the replay's one change: while it and the reads it started run, up to REPLAY_QUIET_MS.
    private fun holding() = replayBegan != 0L && System.nanoTime() - replayBegan < REPLAY_QUIET_MS * 1_000_000

    /** The conversations the event being handled changed, when it changed nothing else (set by [realtime] and [typed]); null for the whole list. */
    private var eventScope: List<String>? = null

    // ---- Catching up after a replay ----

    /** The last event of the replay a resumed feed opens with; 0 when there is none under way. */
    private var replayHead = 0L
    private var replayEvents = 0
    /**
     * Conversations the replay changed, other than the open one, each read once (the server's row is already as the replay ends), a few at a time beside
     * the replay rather than one per event in its way: the first shows as soon as its read is back, and live events wait for all of them.
     */
    private val replayed = LinkedHashMap<String, Job>()
    private val replayReads = Semaphore(CHAT_READS)

    private fun replaying() = replayHead > 0

    /** Whether [chatId] is part of the conversation open on the screen (in front or not). */
    private fun isOpen(chatId: String) = visible?.let { chatId in membersOf(it) } == true

    /** [chatId]'s row changed: read now, in order; in a replay, beside it, once. The open conversation is always read in order. */
    private suspend fun changed(chatId: String) {
        if (!replaying() || isOpen(chatId)) return refreshChat(chatId)
        if (chatId in replayed) return
        // Undispatched: the read leaves now, rather than once this thread has handled the rest of the replay.
        replayed[chatId] = scope.launch(start = CoroutineStart.UNDISPATCHED) { replayReads.withPermit { readChats(listOf(chatId)) } }
    }

    // The replay has been handed on: once the conversations it changed have been read, live events go on.
    private suspend fun caughtUp() {
        val reads = replayed.values.toList()
        replayed.clear()
        replayHead = 0
        reads.joinAll()
        // The replay's one change, drawn now.
        replayBegan = 0L
        publish("catch_up")
        log(Opening.line("caught_up", "events=$replayEvents chats=${reads.size}"))
        // Kept now with where the feed stands, so an app ended without leaving the screen (a crash) does not replay all of it again.
        if (replayEvents > 0) scope.launch { remember() }
    }

    // Rows read a few at a time; one that changed here while it was read (a deletion) is not put back, and one that could not be read is owed.
    private suspend fun readChats(ids: List<String>) {
        if (ids.isEmpty()) return
        val asked = summaries.version()
        val gate = Semaphore(CHAT_READS)
        val read = withContext(Dispatchers.IO) {
            ids.map { id ->
                async { gate.withPermit { id to runCatching { session.read(Methods.ChatsGet, paramsOf(ChatIdParams(id)), ChatSummary.serializer()) } } }
            }.awaitAll()
        }
        for ((id, result) in read) {
            // A connection that went is read again later; a refusal (gone at the service) or an unreadable answer is not.
            if (result.exceptionOrNull() is java.io.IOException) summaries.owe(id)
            else summaries.readBack(id, result.getOrNull(), asked)
        }
        // A replay's reads join its one change (caughtUp draws it).
        if (!holding()) publish("catch_up")
    }

    private suspend fun frame(frame: com.wrenchware.messages.protocol.Incoming.Event) {
        when (frame.kind) {
            EventKinds.Resync -> refreshAll()
            EventKinds.State -> {
                val state = WireJson.decodeFromJsonElement(HostState.serializer(), frame.payload ?: return)
                firesScheduled.value = state.limits?.firesScheduled == true
                // The version this state came over: a server's state is sent as each subscription starts, so it is the connection's own.
                keepsScheduledFiles.value = firesScheduled.value &&
                    ((session.status.value as? Link.Connected)?.version ?: 0) >= com.wrenchware.messages.protocol.SCHEDULED_FILES
                keepsRepeats.value = state.limits?.repeats == true
                firstMessageLimit = state.limits?.maxFirstMessageLength ?: 0
                typingNotes.canSend = state.typing?.canSend == true
                // A merge's pin is passed over while the server says its service waits on sign-in (SignInWaits), and held again once it connects.
                if (signIns.stated(state.scopes)) publish("sign_in")
                if (!pushRegistered) scope.launch { registerPush() }
                val identity = state.identity ?: return
                // A state that names no identity keeps the last one: nothing changed that the phone could see.
                val next = SharedKeys.profileOf(identity.localKey)
                messengerScope = identity.savedScopes.firstOrNull { it.accountId == MESSENGER_ACCOUNT }?.scope
                val scopes = identity.savedScopes.filter { it.scope.isNotBlank() }.associate { it.accountId to it.scope }
                val rescoped = scopes != savedScopes
                savedScopes = scopes
                if (next != profile) {
                    profile = next
                    replica.sync()
                    drafts.letGo(visible)
                    stated = null
                    stateClient()
                }
                if (rescoped) publish("event")
            }
            EventKinds.Shared -> {
                val change = WireJson.decodeFromJsonElement(SharedChange.serializer(), frame.payload ?: return)
                if (!replica.apply(change)) replica.sync()
                writer.moved(change.rows.map { it.key })
                drafts.letGo(visible)
                stateClient()
                lifecycle.dismissOwed(shared(), replica.version)
            }
            // One conversation's copy: only its row is drawn again, with the others changed in the same frame (publishSoon).
            EventKinds.History -> WireJson.decodeFromJsonElement(HistoryChange.serializer(), frame.payload ?: return).let { change -> eventScope = listOf(change.chatId); historyChanged(change) }
            EventKinds.Row -> rowChanged(WireJson.decodeFromJsonElement(com.wrenchware.messages.protocol.HistoryRowChange.serializer(), frame.payload ?: return))
            EventKinds.Realtime -> realtime(WireJson.decodeFromJsonElement(RealtimeEvent.serializer(), frame.payload ?: return))
            EventKinds.Typing -> typed(WireJson.decodeFromJsonElement(TypingUpdate.serializer(), frame.payload ?: return))
            // Pushes turned on, or the server's Firebase files replaced (protocol 27): signed up or not, the offer is asked again now, since a new
            // project forgot this phone's address and a new app may cover its package.
            EventKinds.Account -> when {
                com.wrenchware.messages.push.PushSignal.changed(frame.payload) -> pushChanged()
                // A PC's Add to contacts waits for this phone, or a phone's setting changed (protocol 29).
                com.wrenchware.messages.contacts.PhoneContacts.signalled(frame.payload) -> serveContacts("signal")
            }
        }
    }

    // What the PC's list and conversation do with each kind (ChatListViewModel, ConversationViewModel.Realtime).
    private suspend fun realtime(change: RealtimeEvent) {
        when (change.kind) {
            RealtimeKind.Connected, RealtimeKind.ResyncRequired -> refreshAll()
            RealtimeKind.Disconnected, RealtimeKind.AuthenticationRequired -> visible?.let { permissions(it) }
            RealtimeKind.ChatChanged -> (change.ids ?: listOfNotNull(change.chatId)).distinct().also { eventScope = it }.forEach { changed(it) }
            RealtimeKind.ChatDeleted -> (change.ids ?: listOfNotNull(change.chatId)).forEach {
                summaries.changedHere(it, null); threadCopy.forget(it, stale = false); replayed.remove(it)
            }
            RealtimeKind.MessageChanged -> {
                val chatId = change.chatId ?: return
                eventScope = listOf(chatId)
                val conversation = threadCopy.handle(chatId)
                val arrived = ArrayList<ChatMessage>()
                // The server's history change carries the messages and follows its event a moment later (historyChanged), for what is not on screen. One
                // open on screen reads them now, so a new message shows and is read at once and an edit never draws its old words; the change that follows
                // finds them there by id. A copy kept by an older app (no revision) is read again when next opened.
                if (conversation != null && threadCopy.unrevised(chatId)) threadCopy.markStale(chatId)
                else if (conversation != null && isOpen(chatId)) {
                    // Read together, so an album's photos or a burst of edits never wait on each other's round trip in turn.
                    val ids = change.ids.orEmpty()
                    val read = if (ids.size < 2) ids.mapNotNull { resolve(chatId, it) }
                        else kotlinx.coroutines.coroutineScope { ids.map { id -> async { resolve(chatId, id) } }.awaitAll().filterNotNull() }
                    for (message in read) threadCopy.resolved(chatId, conversation, message)
                    arrived += read
                }
                if (!change.receiptOnly) changed(chatId)
                if (change.isNewMessage == true && !replaying()) typingNotes.landed(chatId, arrived.ifEmpty { listOfNotNull(summaries[chatId]?.preview) })
                if (change.isNewMessage == true && !replaying()) unarchiveMergeOnArrival(chatId, change.ids.orEmpty())
                if (change.isNewMessage == true && conversation != null && isVisible(chatId)) {
                    val open = visible!!
                    markReadNow(open, explicit = false, stillLooking(open))
                }
            }
            RealtimeKind.MessageDeleted -> {
                val chatId = change.chatId ?: return
                eventScope = listOf(chatId)
                threadCopy.edit(chatId) { messages -> messages.filter { it.id !in change.ids.orEmpty() } }
                changed(chatId)
            }
            else -> {}
        }
    }

    /**
     * A message just arrived from someone else in a member of an archived merge brings the merge back to the inbox, as the PC's IncomingMessageUnarchiver
     * does: a merge's archive is the merges row's, which each client changes itself (the server's host returns only the conversations outside merges).
     * Without this a merge archived from the phone would stay hidden when its person writes, unless the PC is running. Both writing false is the same
     * row; a message older than [ARRIVAL_WINDOW] (a catch-up, not an arrival) leaves it be.
     */
    private suspend fun unarchiveMergeOnArrival(chatId: String, ids: List<String>) {
        val merge = shared().merges.firstOrNull { m -> m.archived && m.members.any { it.id == chatId } } ?: return
        val now = Instant.now()
        val arrived = ids.any { id ->
            val message = threadCopy.messagesOf(chatId)?.firstOrNull { it.id == id } ?: resolve(chatId, id)
            message != null && !message.isOutgoing && !message.isHidden && message.type != "system" &&
                Duration.between(message.timestamp, now) < ARRIVAL_WINDOW
        }
        if (!arrived) return
        log("live merge unarchived on arrival")
        writeShared { setMergeFields(merge.id, mapOf("Archived" to JsonPrimitive(false))) }
    }

    // ---- Reads ----

    // The whole list runs beside the feed rather than in it: a large list is some 47 pages at about half a second each, and a feed held that long
    // shows nothing new for most of a minute, with the list blank until the last page. A refresh asked for while one runs makes one more after it,
    // never two at once.
    private var refreshing: Job? = null
    /** The subscription said resync: the resync event the server sends next is the same news, which the subscription's own refresh covers. */
    private var resyncCovered = false

    private fun refreshAll() = refresh(RowList.Read.Whole)

    private fun refresh(kind: RowList.Read) {
        summaries.want(kind)
        if (refreshing?.isActive == true) return
        refreshing = scope.launch {
            while (true) {
                val now = summaries.nextRead() ?: break
                try {
                    readList(whole = now == RowList.Read.Whole)
                } catch (e: java.io.IOException) {
                    // The connection went while the list was read; the next one's subscription reads it again (a whole read stays owed).
                    return@launch
                } catch (e: ServerRefused) {
                    return@launch
                } catch (e: kotlinx.serialization.SerializationException) {
                    log("live list unreadable")
                    return@launch
                }
            }
        }
    }

    // What changed since the list and the copies were last brought up to date, from the server's one ordered feed (history.feed, protocol 25): the rows,
    // each with its last message from the server's copy, and the messages of every conversation together, in one order. The server answers from its own
    // store, so this is quick however long the list (chats.sync has the server read every service's whole list first, most of a minute on a large one).
    // [whole] (the feed started over, or an event was cut off) reads the shared rows again first. Beside it, the conversation on screen is synced.
    private suspend fun readList(whole: Boolean) {
        // The conversation on screen first, beside the list: it is what the person is looking at.
        val looking = scope.launch { readOpenConversations() }
        // The shared rows first (one quick read): merges and labels then apply from the first page, and a copy kept after it carries them. A replay
        // brought every change to them already.
        if (whole) { replica.sync(); drafts.letGo(visible) }
        // The kept list's own revision is what the feed reads on from.
        recalledList.await()
        readFeed()
        // Rows the feed brought that a change here was newer than (and rows a push could not take): read as they are now.
        readChats(summaries.owed())
        summaries.listed()
        loadingState.value = false
        looking.join()
        visible?.let { permissions(it) }
        publish("list")
        remember()
        scope.launch { checkCopies() }
        keepAhead()
    }

    private var keepingAhead: kotlinx.coroutines.Job? = null

    /**
     * The list's newest [ThreadCopy.KEEP_AHEAD] conversations kept on the phone before they are opened, so any of them opens drawn whole at once rather than
     * with its newest line alone until the connection and its page come. After a list read in front, those with no copy here are read one
     * at a time, newest first, from what the server already holds (history.sync held only, protocol 34): the server reads no service for any of them, so it
     * is never asked of a server below 34. Never Instagram's (its reads are budgeted), nor a call record's, whose preview is its whole history.
     */
    private fun keepAhead() {
        if (keepingAhead?.isActive == true || !foreground) return
        val version = (session.status.value as? Link.Connected)?.version ?: return
        if (version < com.wrenchware.messages.protocol.HELD_SYNC) return
        keepingAhead = scope.launch {
            val wanted = summaries.values.asSequence()
                .filter { chat -> serviceOf(chat.id).let { it != null && it != Service.Instagram } && !MergeEdits.isCall(chat) }
                .sortedByDescending { it.lastActivity ?: Instant.EPOCH }
                .take(ThreadCopy.KEEP_AHEAD).map { it.id }.toList()
            val missing = threadCopy.notKept(wanted)
            if (missing.isEmpty()) return@launch
            val clock = System.nanoTime()
            var kept = 0
            var refused = 0
            for (id in missing) {
                if (!foreground || !connected) break
                val result = try {
                    session.read(Methods.HistorySync, paramsOf(HistorySyncParams(id, null, heldOnly = true)), HistorySyncResult.serializer())
                } catch (e: ServerRefused) {
                    // Not held by the server yet: kept when it is, or opened.
                    refused++; continue
                } catch (e: java.io.IOException) {
                    break
                } catch (e: kotlinx.serialization.SerializationException) {
                    refused++; continue
                }
                if (threadCopy.readAhead(id, null, result)) kept++
                // One at a time, so the screens' own reads never wait behind a run of these.
                delay(KEEP_AHEAD_PACE_MS)
            }
            log("live kept ahead wanted=${wanted.size} missing=${missing.size} kept=$kept refused=$refused ms=${(System.nanoTime() - clock) / 1_000_000}")
        }
    }

    /** When the copies held were last compared with the server's ([checkCopies]). */
    private var checkedAt = 0L

    /**
     * The copies held compared with the server's by fingerprint (history.verify, reads no service), at most every
     * [CHECK_EVERY_MS]: one that drifted from the server's is how a thread shows a message twice or misses one while the PC's is right. One that differs is
     * read again from the server's newest when next opened. Counts only in the diary.
     */
    internal suspend fun checkCopies(now: Long = System.currentTimeMillis()): Unit = withContext(confined) {
        if (now - checkedAt < CHECK_EVERY_MS) return@withContext
        val asked = threadCopy.digests(CHECK_COPIES)
        // Nothing held yet (the list read at launch): the half hour starts with the first check that compares something.
        if (asked.isEmpty()) return@withContext
        checkedAt = now
        val result = runCatching { session.read(Methods.HistoryVerify, paramsOf(HistoryVerifyParams(asked)), HistoryVerifyResult.serializer()) }
            .onFailure { log("live history check failed type=${it.javaClass.simpleName}") }.getOrNull() ?: return@withContext
        val sent = asked.associateBy { it.chatId }
        var same = 0; var differ = 0; var behind = 0; var unknown = 0
        for (check in result.chats) when (check.outcome) {
            "same" -> same++
            "behind" -> behind++
            "differ" -> {
                differ++
                // Unless it moved on since it was compared: then the next check says.
                if (threadCopy.differs(check.chatId, sent[check.chatId]?.revision)) {
                    // The one on screen is read again now, as one behind a change is: left stale, it would not be marked read until reopened.
                    if (isOpen(check.chatId)) scope.launch { took(check.chatId, sync(check.chatId)); publish(listOf(check.chatId), "history_sync") }
                }
            }
            else -> unknown++
        }
        log("live history check chats=${asked.size} same=$same differ=$differ behind=$behind unknown=$unknown")
    }

    // The feed from the list's revision, answer after answer until it says nothing more, each applied as it comes. A start-over (none kept, or the server's
    // store began again) lists every row; any row it did not list has left.
    private suspend fun readFeed() {
        val clock = System.nanoTime()
        val began = summaries.version()
        var since = summaries.revision
        var page: String? = null
        var listed: HashSet<String>? = null
        var pages = 0
        var rows = 0
        var changes = 0
        while (true) {
            val result = session.read(Methods.HistoryFeed, paramsOf(HistoryFeedParams(if (page == null) since else null, page)), HistoryFeedResult.serializer())
            pages++
            if (result.reset) listed = HashSet()
            listed?.addAll(result.rows.map { it.id })
            takeFeed(result, began)
            rows += result.rows.size
            changes += result.changes.size
            if (pages == 1) {
                log(Opening.line("listed", "page=1 rows=${result.rows.size} feed=true"))
                loadingState.value = false
                if (!holding()) publish("list")
            }
            if (result.next != null) { page = result.next; continue }
            page = null
            since = result.revision
            if (!result.more) break
        }
        summaries.finish(since, listed, began, ::forgetCopy)
        log("live list feed pages=$pages rows=$rows changes=$changes reset=${listed != null} ms=${(System.nanoTime() - clock) / 1_000_000}")
    }

    /**
     * One answer of the feed into the list ([RowList.take]) and the copies: a row that left takes its copy with it, and each change goes into the copy held,
     * or the one kept on the phone, that has reached its start.
     */
    private suspend fun takeFeed(result: HistoryFeedResult, version: Long) {
        summaries.take(result, version, ::forgetCopy)
        for (change in result.changes) {
            // Behind the change, or started over on the server: read again from its revision when next opened, at once when it is open.
            if (threadCopy.changed(change) && isOpen(change.chatId)) scope.launch {
                took(change.chatId, sync(change.chatId))
                publish(listOf(change.chatId), "history_sync")
            }
        }
    }

    // A row that left the list (deleted on the service, or not listed by a start-over): its conversation goes from memory too, unless it is on screen,
    // where it stays drawn until left.
    private fun forgetCopy(id: String) {
        threadCopy.notStale(id)
        if (!isOpen(id)) threadCopy.forget(id, stale = false)
    }

    // The conversation on screen is synced now; the others held wait until they are next opened, rather than one after another at every connection (the
    // PC's MarkAllNeedRead). Only what changed while the connection was away is read. A member on screen not held yet (its page never came: opened
    // while the server was away) is read now too, as its thread draws nothing until it is (ThreadCopy.draw).
    private suspend fun readOpenConversations() {
        val open = visible
        val looking = open?.let { membersOf(it) }.orEmpty()
        // Not one an opening is reading: it draws the phone's copy first, which a newest page read here would have taken the place of.
        val unread = open?.let { unheld(it) }.orEmpty().filter { !threadCopy.reading(it) }
        for (id in threadCopy.heldIds() + unread) {
            if (id !in looking) { threadCopy.markStale(id); continue }
            val result = sync(id)
            took(id, result)
            if (result == null) { threadCopy.markStale(id); continue }
            log(Opening.line("conversation", "via=reconnect whole=true changed=${result.messages.size} reset=${result.reset}"))
        }
        publish("reconnect")
        // Its thread waited for this page, so it was not read when opened (open): read now, if it is still looked at.
        if (unread.isNotEmpty() && open != null && foreground && visible == open) markReadNow(open, explicit = false, stillLooking(open))
    }

    private suspend fun refreshChat(chatId: String) {
        val chat = try {
            session.read(Methods.ChatsGet, paramsOf(ChatIdParams(chatId)), ChatSummary.serializer())
        } catch (e: java.io.IOException) {
            summaries.owe(chatId)
            return
        } catch (e: ServerRefused) {
            return
        } catch (e: kotlinx.serialization.SerializationException) {
            return
        }
        // Read in order: nothing changed here since.
        summaries.readBack(chatId, chat, asked = null)
    }

    private suspend fun resolve(chatId: String, messageId: String): ChatMessage? =
        runCatching { session.read(Methods.MessagesResolve, paramsOf(MessageIdParams(chatId, messageId)), ChatMessage.serializer()) }.getOrNull()

    // ---- The server's whole history (protocol 24, WholeHistory) ----

    // [members]' pages read together off this thread, each from the revision held here, taken first on this thread, which alone touches the copies.
    private suspend fun readPages(members: List<String>): List<Pair<String, HistorySyncResult?>> {
        val since = members.map { it to threadCopy.syncRevision(it) }
        return withContext(Dispatchers.IO) { since.map { (member, revision) -> async { member to sync(member, revision) } }.awaitAll() }
    }

    /**
     * A page asked for an open thread ([sync]), into its copy. One that did not come with the phone connected is a failed page, which its thread says so of
     * with Try again, rather than waiting for the next change or connection. True when it came.
     */
    private fun took(member: String, result: HistorySyncResult?): Boolean {
        if (result != null) { threadCopy.synced(member, result); return true }
        if (connected) threadCopy.pageFailed(member)
        return false
    }

    /** What changed in [member] since the copy held of it, or its newest when none is held; null when the server did not answer. */
    private suspend fun sync(member: String, since: String? = threadCopy.syncRevision(member)): HistorySyncResult? =
        runCatching { session.read(Methods.HistorySync, paramsOf(HistorySyncParams(member, since)), HistorySyncResult.serializer()) }
            .onFailure { log("live history sync failed type=${it.javaClass.simpleName}") }.getOrNull()

    /**
     * A change to the server's copy of one conversation, a moment after the realtime event it came with: into what is held, or the copy kept on the phone, when that
     * is at the change's start. One behind is read again from its revision: at once when it is open, otherwise when next opened.
     */
    private suspend fun historyChanged(change: HistoryChange) {
        val chatId = change.chatId
        lastChange[chatId] = change.messages
        if (lastChange.size > 64) lastChange.keys.firstOrNull { it != chatId }?.let { lastChange.remove(it) }
        val behind = threadCopy.changed(change)
        // A member on screen whose page never came (it failed with the server there) waits with an empty thread: read when the server says it changed,
        // as it does when it has finished filling it, rather than again on a timer (a sync of a conversation the server has not filled reads the service).
        val open = visible
        val owed = open != null && chatId in unheld(open) && !threadCopy.reading(chatId)
        if (!owed && (!behind || !isOpen(chatId))) return
        scope.launch {
            val came = took(chatId, sync(chatId))
            publish(listOf(chatId), "history_sync")
            if (!came) return@launch
            // Not read while its thread waited (markReadNow): read now, if it is still looked at.
            if (owed && foreground && visible == open) markReadNow(open!!, explicit = false, stillLooking(open))
        }
    }

    // A row the server built again by itself (its copy moved, or an event named it): the list follows with nothing to read, as the feed would bring it.
    private fun rowChanged(change: com.wrenchware.messages.protocol.HistoryRowChange) {
        eventScope = listOf(change.chatId)
        summaries.changedHere(change.chatId, change.row)
        if (change.row == null) threadCopy.forget(change.chatId)
    }

    /** The revision of the copy of [chatId] held or kept here, for a push's catch-up to sync from (PushCatchUp). */
    suspend fun revisionOf(chatId: String): String? = withContext(confined) { threadCopy.revisionOf(chatId) }

    // Whether each conversation behind what is open takes a message now (chats.sendPermission), as the PC's composer asks: a refusal shows the
    // provider's words in place of the composer. One that is read only, or a call record, takes none.
    private suspend fun permissions(id: String) {
        for (member in membersOf(id)) {
            val chat = summaries[member]
            if (chat != null && (chat.isReadOnly || MergeEdits.isCall(chat))) { blocked[member] = CANNOT_REPLY; continue }
            val answer = runCatching { session.read(Methods.ChatsSendPermission, paramsOf(ChatIdParams(member)), SendPermission.serializer()) }.getOrNull() ?: continue
            if (answer.allowed) blocked.remove(member) else blocked[member] = answer.reason.ifBlank { CANNOT_REPLY }
        }
    }

    /** The provider conversations behind what the list shows as [id]: a merge's members, or the one conversation. */
    private fun membersOf(id: String): List<String> {
        val merge = shared().merges.firstOrNull { it.id == id }
        return merge?.let { MergeEdits.displayMembers(it, summaries).map { member -> member.id } } ?: listOf(id)
    }

    // As MergedChatReader on the PC: a Voice call/voicemail preview is its complete single-message history, including the
    // media reference. Folding hundreds of records must not open hundreds of history requests (or download their audio).
    private fun callPreview(id: String): ChatMessage? = summaries[id]?.takeIf { MergeEdits.isCall(it) }?.preview
    private fun heldMessages(id: String): List<ChatMessage> = callPreview(id)?.let { listOf(it) } ?: threadCopy.messagesOf(id).orEmpty()

    /** Opens what the list shows as [id]: its newest page from the server (each member's, for a merge), then reads it if it is still open in front. */
    fun open(id: String) = scope.launch {
        // A merge's route waits from the first frame until its look-back ends, which it always does, however the opening ends (RouteLooks).
        val look = if (isMerge(id)) routeLooks.began(id) else null
        var pagesCame = false
        try { pagesCame = opening(id) }
        finally {
            // Where a merge sends, once its members' pages are in: behind the read above, which it must not hold up.
            if (look != null) scope.launch { lookBack(id, pagesCame, stillLooking(id), look) }
        }
    }

    // The opening of [id]; whether every member's page came, which its look-back needs.
    private suspend fun opening(id: String): Boolean {
        visible = id
        visit++
        // A hold from another app's link lasts for the visit it opened, not for another conversation or a later visit.
        readHold?.let { hold -> readHold = if (hold.id == id && hold.visit == null) hold.copy(visit = visit) else null }
        lookingChanged()
        // When it began opening, for the diary's lines on what it draws from here.
        val opened = threadCopy.opened(id)
        val members = membersOf(id)
        val foldedCalls = if (isMerge(id)) members.filter { callPreview(it) != null }.toSet() else emptySet()
        foldedCalls.forEach { threadCopy.forget(it) }
        threadCopy.visit(members)
        trimHeld()
        // The members read below, marked before a copy kept on the phone is drawn.
        val reading = threadCopy.toRead(members, foldedCalls)
        threadCopy.beginReading(reading)
        // The row as the list drew it holds those members' newest only: drawn again at once, before the screen shows it.
        if (isMerge(id) && reading.isNotEmpty()) publish(listOf(id), "open_first")
        // A conversation kept on the phone draws at once, as the PC draws its kept history; its newest page is read behind it.
        val notHeld = unheld(id)
        val kept = if (notHeld.isEmpty()) null else threadCopy.recallKept(notHeld)
        if (kept != null) {
            if (kept.isNotEmpty()) {
                log("live conversations kept count=${kept.size} unrevised=${kept.count { it.revision == null }}")
                publish(listOf(id), "open_kept")
            }
            // Its thread draws nothing until the sync comes (ThreadCopy.draw).
            if (kept.size < notHeld.size) log("live conversations not kept count=${notHeld.size - kept.size}")
        }
        // Read on this phone the moment it is opened, rather than bold for the seconds the connection and page take. Only here: the service is
        // told below, once the page has come, so it is never read up to an older message; something newer than this is unread again.
        if (foreground && visible == id && readHold?.id != id && reads.openedEarly(members.mapNotNull { summaries[it] })) publish(listOf(id), "open_read_early")
        val loads = threadCopy.toRead(members, foldedCalls)
        // Whether every member read here came: only then does the server hold each, which a look-back from its copy alone needs (lookBack).
        var pagesCame = true
        if (loads.isNotEmpty()) {
            // What is held is asked only for what changed since its revision, and one not held for its newest. Nothing is guessed: the copy is whole from
            // its newest down to its oldest once the answer is in.
            val synced = try { readPages(loads) } finally { threadCopy.endReading(reading) }
            for ((member, result) in synced) took(member, result)
            opened.page = if (synced.none { it.second != null }) ThreadCopy.PAGE_FAILED else ThreadCopy.PAGE_CAME
            pagesCame = synced.all { it.second != null }
            publish(listOf(id), "open_page")
            log(Opening.line("conversation", "via=open read=${synced.count { it.second != null }} whole=true " +
                "changed=${synced.sumOf { it.second?.messages?.size ?: 0 }} reset=${synced.count { it.second?.reset == true }}"))
        } else {
            opened.page = ThreadCopy.PAGE_NONE
        }
        threadCopy.endReading(reading)
        permissions(id)
        publish(listOf(id), "open_permissions")
        // Only if the person is still looking at it: one tapped and left while its history came is not read.
        if (foreground && visible == id) markReadNow(id, explicit = false, stillLooking(id))
        // As after a list read, at most every half hour: one left open on a steady connection reads no list for hours.
        scope.launch { checkCopies() }
        return pagesCame
    }

    /**
     * Try again on a thread whose page failed while connected: each member whose page failed is asked once more, once per tap; its thread shows it
     * loading meanwhile. Nothing asks again by itself: a sync of a conversation the server has not filled reads the service.
     */
    fun retryPage(id: String) = scope.launch {
        // The visit tapped in: one left and opened again meanwhile reads by its own page, not this one.
        val looking = stillLooking(id)
        val again = threadCopy.retry(membersOf(id))
        if (again.isEmpty()) return@launch
        threadCopy.beginReading(again)
        publish(listOf(id), "page_retry")
        val synced = try { readPages(again) } finally { threadCopy.endReading(again) }
        for ((member, result) in synced) took(member, result)
        publish(listOf(id), "page_retry")
        log("live history retry read=${synced.count { it.second != null }} of=${again.size}")
        if (looking()) markReadNow(id, explicit = false, looking)
        // The tap brought the pages an opening's look-back had waited for: it looks back now.
        // Only for the visit that tapped: one left and opened again meanwhile looks for itself, and a stale look would end its look as this one's.
        if (synced.all { it.second != null } && isMerge(id) && looking()) lookBack(id, pagesCame = true, looking, routeLooks.began(id))
    }

    // The members of what the list shows as [id] whose thread waits for their page (ThreadCopy.draw): not held, and not call records a merge draws from
    // their previews.
    private fun unheld(id: String) = membersOf(id).filter { !threadCopy.holds(it) && !(isMerge(id) && callPreview(it) != null) }

    fun close(id: String) = scope.launch {
        if (visible == id) { visible = null; lookingChanged() }
        routeLooks.left(id)
        drafts.letGo(visible)
        // Still drawn as the screen leaves it: the diary's thread lines follow it through this last change.
        leaving = id
        try {
            // Left before its page came and the service was told: bold again, as it still is there.
            val takenBack = membersOf(id).count(reads::takeBackEarly)
            if (takenBack > 0) {
                log("live read early taken back count=$takenBack stayed_ms=${threadCopy.sinceOpened(id)} " +
                    "page=${threadCopy.opening(id)?.page ?: ThreadCopy.PAGE_NOT_YET}")
                publish(listOf(id), "close")
            }
            trimHeld()
        } finally {
            leaving = null
            threadCopy.closed(id)
        }
    }

    // Closed conversations past the few opened most recently go from memory (ThreadCopy.letGo). Their rows draw the server's line, which is the newest
    // message of its copy: nothing of what they held is needed for it.
    private fun trimHeld() {
        val open = visible?.let { membersOf(it) }.orEmpty()
        // One with a send on its way stays: its own copy is matched against what is held. A send that failed is matched against nothing, and would keep
        // its conversation held for the rest of the run.
        val going = threadCopy.letGo(open) { id -> pending.any { it.chatId == id && it.status != Status.Failed } }
        if (going.isNotEmpty()) {
            log("live conversations let go count=${going.size} held=${threadCopy.heldIds().size}")
            publish(going, "let_go")
        }
    }

    /** The next older page of what the list shows as [id] (ThreadCopy.loadOlder), from the server's whole copy. */
    fun loadOlder(id: String, onlyIf: () -> Boolean = { true }) = scope.launch {
        threadCopy.loadOlder(id, isMerge(id), { membersOf(id) }, { callPreview(it) != null }, { summaries[it]?.preview },
            read = { member, oldest ->
                session.read(Methods.HistoryOlder, paramsOf(HistoryOlderParams(member, oldest.timestamp, oldest.sortKey, oldest.id)), HistoryOlderResult.serializer())
            },
            drew = { publish(listOf(id), "older") }, onlyIf = onlyIf)
    }

    // At a new subscription: the conversation on screen whose older page failed is read again, once for this connection.
    private fun retryOlder() {
        val due = threadCopy.olderRetryDue(visible?.takeIf { foreground }) ?: return
        log("live history older retried")
        // Asked again as the load begins: a close queued before it ends the retry (an older page can be a request to the service, Instagram's among them).
        loadOlder(due, onlyIf = stillLooking(due))
    }

    fun setForeground(value: Boolean) = scope.launch {
        foreground = value
        lookingChanged()
        // A merge's look-back cut short by going behind looks again, rather than leaving the person to choose a service after a moment away.
        if (value) visible?.takeIf(::isMerge)?.let { id ->
            routeLooks.resume(id)?.let { look -> publish(listOf(id), "route_resume"); scope.launch { lookBack(id, unheld(id).isEmpty(), stillLooking(id), look) } }
        }
        // Drawn while the check below waits on the server, not ahead of it.
        if (value && timerOwed) { timerOwed = false; scope.launch { publish("timer") } }
        // Back in front, the state the phone says anyway doubles as a check that the connection still answers: Android may have frozen the app with it
        // open, and a connection neither end has seen die would otherwise hold every read until its ping fails (tens of seconds).
        stateClient(probe = value)
        if (value) visible?.let { open -> markReadNow(open, explicit = false, stillLooking(open)) }
    }

    private fun isVisible(chatId: String) = foreground && visible != null && chatId in membersOf(visible!!)

    // Counts openings of a conversation: an automatic read belongs to the visit that decided it. Left and opened again while its mark waited for a connection,
    // the new visit marks for itself once its own page is in (Google Voice marks the whole thread, so the old mark could take in what arrived since).
    @Volatile private var visit = 0L

    /** Whether the person is still on the visit to [open] that is on screen now: an automatic read's [markReadNow] check, asked right before it leaves. */
    private fun stillLooking(open: String): () -> Boolean {
        val decided = visit
        return { foreground && visible == open && visit == decided }
    }

    // What this phone tells the server of itself (client.state), whenever any of it changes: present while the app is in front, never busy, the services
    // read privately as the shared choice says (all of them until it is known), and no objection to link previews, so the PC's own choice decides
    // (the server takes previews only when every device agrees).
    // One report at a time, each followed by the newest wanted: a slow one (a probe kept for a send, then said again as a plain read) that finished after the
    // app left the front would otherwise leave the server taking the phone for present, sending it no pushes until the connection ends.
    private val stating = kotlinx.coroutines.sync.Mutex()

    private suspend fun stateClient(probe: Boolean = false) = stating.withLock {
        var asProbe = probe
        // Bounded: two reports catch up with one change made while the first was out; more would only chase a phone going back and forth.
        repeat(STATE_REPORTS) {
            val view = shared()
            val next = ClientStateParams(presence = foreground, busy = false,
                privateReading = SharedKeys.PrivateReadingWords.filter { !view.known || view.readsPrivately(it) }, linkPreviews = true)
            if (next == stated || session.status.value !is Link.Connected) return@withLock
            try {
                if (asProbe) session.probe(Methods.ClientState, paramsOf(next), PROBE_MS) else session.read(Methods.ClientState, paramsOf(next))
                stated = next
            } catch (e: com.wrenchware.messages.protocol.ProbeUnanswered) {
                // Kept for a change still outstanding on it: said again as a plain read, which waits its full time for the answer.
                if (!e.kept) return@withLock
            } catch (e: ServerRefused) {
                return@withLock
            } catch (e: java.io.IOException) {
                return@withLock
            }
            asProbe = false
        }
    }

    // ---- Changes ----

    /**
     * Marks what the list shows as [id] read up to its newest message, member by member for a merge, unread members first. A service read privately is
     * told nothing (the PC's gate, PrivateReadingGate): the phone shows it read itself instead. [explicit] is a read the person asked for by name (a
     * notification's Mark read); nothing on the phone is one yet, and a bulk read never is, so the server applies its own private reading as well.
     */
    fun markRead(id: String, explicit: Boolean = false) = scope.launch { markReadNow(id, explicit) }

    /**
     * Google Voice's call records and voicemails (a thread each) it still lists unread, last active before [before], newest first. The phone reads the
     * whole list where the PC reads a page, so years of them can show bold here and nowhere else: Voice is told once, for both apps.
     */
    // On the inbox's own thread: read from the screen's, the rows can change under it and throw.
    suspend fun oldCallRecords(before: Instant): List<String> = withContext(confined) { summaries.values
        .filter { it.isCallHistory && serviceOf(it.id) == Service.GoogleVoice && it.unreadCount > 0 && !it.isSpam && (it.lastActivity ?: Instant.EPOCH) < before }
        .sortedByDescending { it.lastActivity }.map { it.id } }

    /**
     * Tells Voice each of [ids] is read, one at a time with a pause between, through the same read as opening one (its gate, private reading, and the
     * server's own check that Voice can take it); [progress] hears how many have gone. What Voice took, as the list then shows it.
     */
    fun markCallRecordsRead(ids: List<String>, progress: (Int) -> Unit = {}) = scope.async {
        ids.forEachIndexed { i, id ->
            markReadNow(id, explicit = true)
            progress(i + 1)
            delay(CALL_READ_PACE_MS)
        }
        val taken = ids.count { effectiveUnread(summaries[it]) == 0 }
        log("live old calls read asked=${ids.size} taken=$taken")
        taken
    }

    // [wanted] is asked again before each call: a read decided before a wait (the connection, canMarkRead) is not made if the person has left.
    // Reading a conversation takes off its mark as unread and calls off its reminder, on every device (the PC's MarkedUnread_Cleared and ChatMenu).
    // True when it changed a row of the person's settings, which the list then draws again.
    private fun clearOnRead(id: String, view: SharedView): Boolean {
        val me = profile ?: return false
        val merge = if (isMerge(id)) view.merges.firstOrNull { it.id == id } ?: return false else null
        val plan = ReadClears.plan(view, me, id, merge, membersOf(id), Instant.now())
        if (plan.mergeFields.isNotEmpty()) runCatching { setMergeFields(id, plan.mergeFields) }
        plan.unsnooze.forEach { writer.set(it, null) }
        plan.off.forEach { writer.set(it, PreferenceRows.off()) }
        if (!plan.isEmpty) scope.launch { writer.flush() }
        return !plan.isEmpty
    }

    // A conversation another app opened (an sms: link, the dialer's Message): not read by being on screen until the person touches or types in it, as
    // any app or web page can open one. [visit] is the visit it opened, once open() has begun it.
    private data class ReadHold(val id: String, val visit: Long?)
    @Volatile private var readHold: ReadHold? = null

    /** [id] is about to open at another app's asking: it is not marked read until [touched]. Set before the screen opens it. */
    fun holdRead(id: String) { readHold = ReadHold(id, null) }

    /** The person touched or typed in [id]: a hold from another app's link ends, and it is read as any open conversation is. */
    fun touched(id: String) {
        if (readHold?.id != id) return
        scope.launch {
            if (readHold?.id != id) return@launch
            readHold = null
            log("live read hold ended reason=touched")
            if (foreground && visible == id) markReadNow(id, explicit = false, stillLooking(id))
        }
    }

    private suspend fun markReadNow(id: String, explicit: Boolean, wanted: () -> Boolean = { true }) {
        if (!explicit && readHold?.id == id) { log("live read held back reason=outside"); return }
        // Opening one waits for its page when its copy is older than the server's, or, open on screen, when it has none yet and its thread shows none of its
        // messages (ReadState.begin): told read sooner, the service would take it as read up to the list's newest line, unseen.
        val waiting = if (explicit) 0 else (membersOf(id).filter(threadCopy::isStale) + if (id == visible) unheld(id) else emptyList()).distinct().size
        if (!reads.begin(membersOf(id), explicit, waiting)) return
        val view = shared()
        // Only this conversation's row is drawn again, and only for what changed: the whole list two or three times a read, and once per conversation
        // in Mark all read, would be most of a read's cost.
        val cleared = clearOnRead(id, view)
        val listed = membersOf(id).mapNotNull { summaries[it] }
        val members = (if (isMerge(id)) MergeEdits.toMarkRead(listed) else listed).mapNotNull { chat ->
            val service = serviceOf(chat.id) ?: return@mapNotNull null
            // Asked for by name, the list's own newest line counts: one not read since the last connection is read up to it (ReadState.begin).
            val listLine = listOfNotNull(chat.preview).filter { explicit && !StandIns.isStandIn(it.id) }
            val newest = (callPreview(chat.id)?.let { listOf(it) } ?: threadCopy.messagesOf(chat.id)?.let { it + listLine } ?: listOfNotNull(chat.preview))
                .filter { !it.id.startsWith("local:") }.maxWithOrNull(order)
            ReadState.Member(chat, service, newest?.id, newest?.timestamp, threadCopy.holds(chat.id))
        }
        val told = reads.read(members, view, profile, explicit, wanted)
        if (told.left) return
        if (cleared || told.redraw) publish(listOf(id), "read")
        // Read in front of the person, so its notification is done with. The server tells a phone in front nothing of a read (it reads the change
        // itself): without this, one shown while away would stay after coming back to the conversation already open.
        readOnPhone(id, com.wrenchware.messages.push.Merges(mapOf(id to membersOf(id))))
    }

    /**
     * A send's rows as the thread will draw them while they wait ([ahead]), worked out on the caller's thread so the screen draws them the moment Send is
     * pressed, and the ids they are shown under ([ids]). The inbox's own copy has them a moment later under the same ids: handed over from this thread
     * and back, a send takes three or four frames to appear (160-250 ms on the emulator), where the PC draws it in the turn Send
     * was pressed. Empty [ahead] when the conversation behind the route is not known yet.
     */
    class Sending(val ids: List<String>, val ahead: List<Message>, /** Each file sent, under the key its tile draws it by. */ val files: List<Pair<String, OutgoingFile>> = emptyList())

    private fun newLocal() = "local:" + UUID.randomUUID().toString().replace("-", "")

    private fun outgoingOf(f: OutgoingFile, key: String) = MessageAttachment(
        f.name, if (f.isPicture) "img" else if (f.isVideo) "video" else if (f.isVoiceNote) "audio" else "file",
        f.mimeType, f.length.takeIf { it > 0 }, isVoiceNote = f.isVoiceNote, id = key, width = f.width?.toDouble(), height = f.height?.toDouble(), durationSeconds = f.voiceSeconds,
    )

    // The rows of one waiting message, as mergedMessages draws a pending send: without the conversation's row, which only its own thread reads.
    private fun aheadOf(local: String, chatId: String, via: Member, text: String, replyTo: String?, files: List<Pair<String, OutgoingFile>>, at: Instant): List<Message> {
        val message = ChatMessage(local, chatId, "", null, at, "", text.ifEmpty { null }, "text", isOutgoing = true, replyToId = replyTo,
            attachments = files.map { (key, f) -> outgoingOf(f, key) })
        val one = messageOf(message, null, status = Status.Sending)?.let { if (via.route != null) it.copy(route = via.route) else it } ?: return emptyList()
        return albumOf(message, one)
    }

    /** Sends [text] to the conversation behind [via] (or what the list shows as [id]); its row is shown under the one id it returns. */
    fun send(id: String, text: String, via: Member, replyTo: String?): Sending {
        val local = newLocal()
        val operationId = ProtocolSession.newOperationId()
        val at = Instant.now()
        val ahead = via.chatId?.let { aheadOf(local, it, via, text, replyTo, emptyList(), at) }.orEmpty()
        scope.launch {
            val chatId = via.chatId ?: membersOf(id).first()
            val edit = drafts.edit(id)
            val send = PendingSend(local, chatId, text, replyTo?.let { realOf(it) }, at, operationId, route = via.route, listId = id, known = outgoingHeld(chatId),
                left = session.connected, deadline = at.plusMillis(sendWaitMillis))
            pending += send
            publish(listOf(chatId), "send")
            // On the phone before the draft goes, or an app ended now would lose the words from both. Unkept with no connection to hand, it would wait with nothing behind it.
            if (!lifecycle.keepSends() && !send.left) { lifecycle.notSent(send, COULD_NOT_KEEP, COULD_NOT_KEEP_TO_SEND); return@launch }
            // Sent: the shared draft goes too, on every device.
            drafts.clearSent(id, edit)
            publish(listOf(chatId), "send")
            lifecycle.deliver(send)
        }
        return Sending(listOf(local), ahead)
    }

    /**
     * Sends [files] to what the list shows as [id] through [via], as OutgoingFiles plans them (SendPlan): photos the service puts in one message as one
     * album, every other file its own message, and [caption] with a lone file where the service takes it, else as its own message after them (the PC's
     * "separate text"). Each shows at once from the phone's bytes, and the words with them, where they will be sent, rather than the text appearing
     * only once every picture is up. A file's bytes go up first (media.upload*, a read: nothing is sent until the send names them), then
     * the send, journaled like a text's: an answer lost after it left is asked about, never sent again. Returns the ids the new rows are shown under.
     */
    fun sendFiles(id: String, files: List<OutgoingFile>, caption: String, via: Member): Sending {
        val sends = files.map { file ->
            val local = newLocal()
            pixels.hold(local, file)
            local to file
        }
        val words = caption.trim().ifEmpty { null }
        val wordsLocal = newLocal()
        val at = Instant.now()
        // How they will go, from what was asked while they were picked (prepareFiles), so their rows can be drawn now; null where it is not known yet, and
        // asked below before anything shows.
        val known = via.chatId
        val planned = outgoing.planNow(known, files, words)
        // Photos the service puts in one message (a Messenger album) are drawn as one collage from Send on, under the first photo's id, as the other
        // person sees them: sent one at a time, they would reach the other person as separate photos.
        val ahead = if (known == null || planned == null) emptyList() else planned.laidOut(sends, words, wordsLocal, at).flatMap { piece ->
            aheadOf(piece.local, known, via, piece.text, null, piece.drawn, piece.at)
        }
        scope.launch {
            val chatId = via.chatId ?: membersOf(id).first()
            val edit = drafts.edit(id)
            lifecycle.sendFiles(FilesPressed(id, chatId, sends, words, wordsLocal, at, via.route), { planned ?: outgoing.plan(chatId, files, words) }) {
                drafts.clearSent(id, edit)
            }
        }
        // Whether the rows could be drawn at once (ahead= above 0), or waited on an answer prepareFiles had not brought yet.
        log("live files sent count=${files.size} album=${planned?.album ?: "unknown"} ahead=${ahead.size}")
        // The words' own row too, where they are known to go after the files.
        return Sending(sends.map { it.first } + listOfNotNull(wordsLocal.takeIf { planned?.wordsApart == true }), ahead, sends)
    }

    // ---- Save contacts from your PC (protocol 29) ----

    /**
     * Says this phone's setting to the server and answers what waits (contacts/PhoneContacts.kt): on each connection, on the `phoneContacts` signal, and when
     * Settings changes the switch ([contactsChanged]). Off the screens' thread, since it reads and writes the phone's contacts.
     */
    private fun serveContacts(why: String) {
        val serve = contacts ?: return
        scope.launch {
            val outcome = withContext(Dispatchers.IO) {
                runCatching { serve { method, params -> session.read(method, params) } }
                    .getOrElse { if (it is kotlinx.coroutines.CancellationException) throw it else "failed type=${it.javaClass.simpleName}" }
            }
            log("live contacts why=$why outcome=$outcome")
        }
    }

    /** Settings turned Save contacts from your PC on or off, or chose another account. */
    fun contactsChanged() = serveContacts("setting")

    // ---- Pushes ----

    @Volatile private var pushRegistered = false
    private val pushing = kotlinx.coroutines.sync.Mutex()
    private val pushState = MutableStateFlow(false)
    /** The server sends this phone notifications: it offered pushes and took this phone's address. */
    val pushOn: StateFlow<Boolean> = pushState.asStateFlow()
    private val pushKeyState = MutableStateFlow(false)
    /** This phone's keystore cannot make the key pushes are sealed to, so none could be opened here. */
    val pushUnsupported: StateFlow<Boolean> = pushKeyState.asStateFlow()

    private val pushNoAppState = MutableStateFlow(false)
    /** The server sends pushes, but its Firebase project has no app for this phone's package: Settings names the one to add. */
    val pushNoApp: StateFlow<Boolean> = pushNoAppState.asStateFlow()
    @Volatile private var missingReported = false

    /**
     * The app came to the front: the offer is asked again while this phone is not signed up, since a server turns pushes on (or gains an app for this
     * package) without an event that says so, and a phone already connected then would wait for its next connection.
     */
    fun recheckPush() {
        if (pushes == null || pushState.value || pushKeyState.value || link.value !is Link.Connected) return
        pushRegistered = false
        scope.launch { registerPush() }
    }

    // The server said its pushes changed: asked again whatever this phone thought, and a missing app reported again if it still is.
    private fun pushChanged() {
        if (pushes == null || pushKeyState.value) return
        log("live push changed")
        pushRegistered = false
        missingReported = false
        scope.launch { registerPush() }
    }

    // Asks what the server offers and, when it offers pushes, registers this phone's address: on every connection, on coming to the front while not signed up
    // (recheckPush), when the server says its pushes changed (pushChanged), and when Firebase changes the token.
    private suspend fun registerPush() {
        val address = pushes ?: return
        if (!pushing.tryLock()) return
        try {
            if (pushRegistered) return
            val offer = runCatching { session.read(Methods.PushOffer, null, com.wrenchware.messages.protocol.PushOffer.serializer()) }.getOrNull() ?: return
            if (!offer.available) {
                pushRegistered = true
                pushNoAppState.value = false
                log("live push offered=false was_on=${pushState.value}")
                pushState.value = false
                heartbeats(false)
                return
            }
            // Some phones that came to Android 12 by an update have a keystore that cannot agree keys: no push could be opened there, so none is asked for.
            val (key, auth) = runCatching { address.publicKey() to address.auth() }.getOrElse {
                pushRegistered = true
                pushKeyState.value = true
                log("live push key unsupported type=${it.javaClass.simpleName}")
                heartbeats(false)
                return
            }
            // The server's Firebase project knows other packages but not this one (a Play install where only the development copy was added): said in Settings
            // rather than left at "not set up", and told to the server for its page.
            if (offer.apps.none { it.`package` == address.packageName }) {
                pushRegistered = true
                pushState.value = false
                pushNoAppState.value = true
                log("live push offered=true app=missing")
                heartbeats(false)
                if (!missingReported) reportMissingApp(address.packageName, key, auth)
                return
            }
            pushNoAppState.value = false
            val token = runCatching { address.tokenFor(offer) }.getOrNull()
            if (token == null) { log("live push token=none"); return }
            // The version this registration is made at, read before the call: a connection dropping just after it answers must not read as a server below 36.
            val version = (session.status.value as? Link.Connected)?.version
            val registration = com.wrenchware.messages.protocol.PushRegisterParams(token, address.packageName,
                java.util.Base64.getEncoder().encodeToString(key), java.util.Base64.getEncoder().encodeToString(auth), backgroundSync = true, heartbeat = true)
            runCatching { session.read(Methods.PushRegister, paramsOf(registration)) }
                .onSuccess {
                    pushRegistered = true; pushState.value = true; log("live push registered")
                    // A server below 36 skipped the ask and sends none.
                    // No version before the call (the connection dropped while the token was read): the one the call went over, if it still holds.
                    (version ?: (session.status.value as? Link.Connected)?.version)?.let { heartbeats(it >= com.wrenchware.messages.protocol.HEARTBEAT) }
                }
                .onFailure { log("live push register failed type=${it.javaClass.simpleName}") }
        } finally {
            pushing.unlock()
        }
    }

    /**
     * Tells the server that its Firebase project lacks this phone's package, so its page can name this phone and the fix: `push.register` with an
     * empty token and the package. A server that reports pushes keeps it beside the device (never a push target, never in place of a working registration) and
     * answers done; an older one refuses it as an invalid registration, which changes nothing there and costs one call a run.
     */
    private suspend fun reportMissingApp(packageName: String, key: ByteArray, auth: ByteArray) {
        missingReported = true
        val report = com.wrenchware.messages.protocol.PushRegisterParams("", packageName,
            java.util.Base64.getEncoder().encodeToString(key), java.util.Base64.getEncoder().encodeToString(auth), backgroundSync = true)
        runCatching { session.read(Methods.PushRegister, paramsOf(report)) }
            .onSuccess { log("live push missing app reported outcome=taken") }
            .onFailure { log("live push missing app reported outcome=refused type=${(it as? ServerRefused)?.error?.code ?: it.javaClass.simpleName}") }
    }

    // ---- Private reading (preferences:private-reading.<service>, shared with every device) ----

    /** Whether [service]'s conversations are read without telling it, as every device reads the choice. No row means private: nothing has been chosen. */
    fun readsPrivately(service: Service): Boolean = shared().readsPrivately(wordOf(service))

    /** Sets the private reading choice for [service], for every device (the PC's Settings → Private reading). */
    fun setPrivateReading(service: Service, private: Boolean) = scope.launch { writeShared { reads.choosePrivateReading(profile!!, service, private) } }

    // ---- Typing ----

    private val typingNotes = Typing(object : TypingPort {
        override fun openNow() = session.openNow()?.let { on ->
            object : TypingLine {
                override suspend fun activity(chatId: String) { session.once(on, Methods.TypingNoteActivity, paramsOf(ChatIdParams(chatId))) }
                override suspend fun typing(chatId: String, wanted: () -> Boolean) {
                    session.once(on, Methods.TypingSet, paramsOf(TypingSetParams(chatId, true, admitted = true)), wanted)
                }
            }
        }
        override fun withheld(chatId: String) = serviceOf(chatId).let { it == null || it == Service.Hermes || shared().readsPrivately(wordOf(it)) }
        override fun clock() = typingClock()
    })

    private fun typed(update: TypingUpdate) {
        val until = typingNotes.heard(update, Instant.now())
        eventScope = listOf(update.chatId)
        // Drawn away when it runs out, if no later frame said so first.
        until ?: return
        scope.launch {
            delay(java.time.Duration.between(Instant.now(), until).toMillis().coerceIn(0, 60_000) + 50)
            publish(listOf(update.chatId), "typing")
        }
    }

    // The person typing, wearing the face their messages wear: a typing frame carries none, and the bubble would otherwise show an initial where the
    // person's own messages show their picture. What they are doing instead, where the service says, is typingLine's (Hermes: "Using terminal").
    private fun personOf(typer: Typing.Typer): com.wrenchware.messages.model.Person {
        val chat = typer.chat
        val who = typer.who
        val face = chat.participants.firstOrNull { it.id == who.userId }?.let { faceOf(chat.id, it.id, it.avatarUrl) }
            ?: peopleOf(chat).let { people -> people.firstOrNull { it.id == who.userId } ?: people.singleOrNull()?.takeIf { !chat.isGroup } }?.face
        return com.wrenchware.messages.model.Person(who.userId, who.displayName, tintOf(who.userId), face)
    }

    /** The composer of what the list shows as [id] changed, sending through [via] (Typing.composing). */
    fun composing(id: String, via: Member, text: String) = scope.launch {
        typingNotes.composing(id, via.chatId ?: membersOf(id).firstOrNull(), text)
    }

    /**
     * The composer of [id] emptied by the app rather than typed empty (a send, an edit begun): a typing note waiting on its connection then sends nothing.
     * Nothing is told the host, as no activity was the person's.
     */
    fun composerCleared(id: String) {
        typingNotes.cleared(id)
        // Again behind a composing launched before it and not yet run, which would write the words back.
        scope.launch { typingNotes.cleared(id) }
    }

    // ---- New chat (contacts.*, groups.*) ----

    /** What starting a conversation came to: it is open under [Opened.id], it needs its first message (Instagram), or it did not happen, in words. */
    sealed interface Started {
        data class Opened(val id: String) : Started
        data class NeedsFirstMessage(val words: String) : Started
        data class Failed(val words: String) : Started
        /** It may have been made (an answer lost, or one that came and could not be read): never asked for again from the same form. */
        data class Unsure(val words: String) : Started
    }

    suspend fun accounts(): List<ChatAccount> = try {
        session.read(Methods.AccountsList, null, ListSerializer(ChatAccount.serializer()))
    } catch (e: CancellationException) {
        throw e
    } catch (e: Exception) {
        log("live accounts failed type=${e.javaClass.simpleName}")
        emptyList()
    }

    /**
     * Every account New chat can look in. accounts.list is Google Messages' own answer and names only its account; the server's identity names the rest
     * (Messenger, each Voice number, Instagram) by the ids its directory routes on, as the PC's New chat adds them beside Google's.
     */
    suspend fun directoryAccounts(): List<String> = (accounts().map { it.id } + savedScopes.keys).filter { it.isNotBlank() }.distinct()

    suspend fun contactOptions(accountId: String): ContactOptions? =
        runCatching { session.read(Methods.ContactsOptions, paramsOf(AccountIdParams(accountId)), ContactOptions.serializer()) }
            .onFailure { log("live contact options failed type=${it.javaClass.simpleName}") }.getOrNull()

    suspend fun groupOptions(accountId: String): GroupOptions? =
        runCatching { session.read(Methods.GroupsOptions, paramsOf(AccountIdParams(accountId)), GroupOptions.serializer()) }
            .onFailure { log("live group options failed type=${it.javaClass.simpleName}") }.getOrNull()

    /** The people the account's service ranks first (Google Messages' phone does); empty for the rest. */
    suspend fun frequent(accountId: String): List<ContactPerson> =
        runCatching { session.read(Methods.ContactsFrequent, paramsOf(AccountIdParams(accountId)), ListSerializer(ContactPerson.serializer())) }.getOrNull().orEmpty()

    private class Found(val people: List<ContactPerson>, val at: Long)
    private val found = LinkedHashMap<Pair<String, String>, Found>()
    private val searchedAt = HashMap<String, Long>()
    private val searchGate = kotlinx.coroutines.sync.Mutex()

    /**
     * The people on [accountId] matching [query], under the PC's rules for a service's own search (RemoteSearchRules): a query of three characters or more,
     * one call at a time and at most one every 900 ms an account, and an answer kept five minutes, so returning to words already asked costs nothing.
     * Messenger and Instagram answer over the network against the person's own account, and being throttled on Instagram risks a checkpoint.
     */
    suspend fun findContacts(accountId: String, query: String): List<ContactPerson> {
        val words = query.trim()
        if (words.length < SEARCH_MINIMUM) return emptyList()
        val key = accountId to words.lowercase()
        return searchGate.withLock {
            val now = android.os.SystemClock.elapsedRealtime()
            found[key]?.takeIf { now - it.at < SEARCH_KEPT_MS }?.let { return@withLock it.people }
            searchedAt[accountId]?.let { last -> (SEARCH_SPACING_MS - (now - last)).takeIf { it > 0 }?.let { delay(it) } }
            searchedAt[accountId] = android.os.SystemClock.elapsedRealtime()
            val people = runCatching {
                session.read(Methods.ContactsFind, paramsOf(ContactsFindParams(accountId, words)), ListSerializer(ContactPerson.serializer()))
            }.getOrNull() ?: return@withLock emptyList()
            found[key] = Found(people, android.os.SystemClock.elapsedRealtime())
            while (found.size > SEARCH_CACHE) found.remove(found.keys.first())
            people
        }
    }

    /** Opens the conversation with [contact]: the one already here, or a new one the service opens without sending anything; Instagram asks for a first message. */
    suspend fun startDirect(contact: ContactPerson): Started {
        // One already listed opens straight away, without asking the service.
        val known = runCatching {
            session.read(Methods.ContactsFindDirect, paramsOf(FindDirectParams(listOf(contact))), FindDirectResult.serializer()).chats.firstOrNull()
        }.getOrNull()
        if (known != null) return opened(known)
        val operation = ProtocolSession.newOperationId()
        return try {
            opened(session.change(operation, Methods.ContactsStartDirect, paramsOf(StartDirectParams(operation, contact, allowInvite = false)), ChatSummary.serializer()))
        } catch (e: ServerRefused) {
            if (e.error.code == ErrorCodes.FirstMessageRequired) Started.NeedsFirstMessage(e.error.message)
            else Started.Failed(e.error.message.ifBlank { COULD_NOT_START })
        } catch (e: OutcomeUnknown) {
            Started.Failed(START_UNKNOWN)
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            Started.Failed(COULD_NOT_START)
        }
    }

    /**
     * Starts the conversation by sending its first message, for a service that opens one no other way. Sent once: an answer that did not arrive may mean it
     * went, so it is reported and never sent again.
     */
    suspend fun startWithMessage(contact: ContactPerson, text: String): Started = lasting("first:" + contact.id) {
        val operation = ProtocolSession.newOperationId()
        try {
            opened(session.change(operation, Methods.ContactsStartWithMessage, paramsOf(StartWithMessageParams(operation, contact, text.trim())), ChatSummary.serializer()))
        } catch (e: ServerRefused) {
            if (e.error.done) Started.Unsure(FIRST_MESSAGE_WENT) else Started.Failed(e.error.message.ifBlank { COULD_NOT_START })
        } catch (e: OutcomeUnknown) {
            Started.Unsure(FIRST_MESSAGE_UNKNOWN)
        } catch (e: kotlinx.serialization.SerializationException) {
            Started.Unsure(FIRST_MESSAGE_WENT)
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            // Whether it left is not known: the same as a lost answer.
            Started.Unsure(FIRST_MESSAGE_UNKNOWN)
        }
    }

    /** Makes a group, seen by everyone in it at once; made once, never asked again: a lost answer may mean it was made. */
    suspend fun createGroup(accountId: String, people: List<ContactPerson>, title: String): Started = lasting("group:$accountId:" + people.map { it.id }.sorted().joinToString(",")) {
        val operation = ProtocolSession.newOperationId()
        try {
            opened(session.change(operation, Methods.GroupsCreate, paramsOf(GroupCreateParams(operation, accountId, people, title.trim())), ChatSummary.serializer()))
        } catch (e: ServerRefused) {
            if (e.error.done) Started.Unsure(GROUP_MADE) else Started.Failed(e.error.message.ifBlank { COULD_NOT_CREATE_GROUP })
        } catch (e: OutcomeUnknown) {
            Started.Unsure(GROUP_UNKNOWN)
        } catch (e: kotlinx.serialization.SerializationException) {
            Started.Unsure(GROUP_MADE)
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            Started.Unsure(GROUP_UNKNOWN)
        }
    }

    /**
     * Runs a create in the inbox's own scope rather than New chat's: closing the sheet mid-call would otherwise cancel it after it may have reached the
     * server, and nobody would hear what it came to. With nobody waiting any more, a failure or an unsure answer is told as a notice; one made is in the list.
     * One that came to [Started.Unsure] is remembered by [key] (who it was for) and not asked for again this run, from any form.
     */
    private suspend fun lasting(key: String, call: suspend () -> Started): Started {
        // Held from the start, so one still on its way (its sheet closed) is not asked for a second time either; let go only once it is certain.
        if (!unsureCreates.add(key)) return Started.Unsure(ALREADY_ASKED)
        val running = scope.async { call().also { if (it !is Started.Unsure) unsureCreates -= key } }
        try {
            return running.await()
        } catch (e: CancellationException) {
            scope.launch {
                when (val outcome = runCatching { running.await() }.getOrNull()) {
                    is Started.Failed -> noticeFlow.tryEmit(outcome.words)
                    is Started.Unsure -> noticeFlow.tryEmit(outcome.words)
                    else -> {}
                }
            }
            throw e
        }
    }

    // A conversation New chat opened: listed at once, even with nothing in it yet, so the screen it opens on has something to draw.
    private suspend fun opened(chat: ChatSummary): Started = withContext(scope.coroutineContext) {
        if (chat.id !in summaries) summaries.changedHere(chat.id, chat)
        started += chat.id
        publish("new_chat")
        Started.Opened(chat.id)
    }

    /** The longest first message the server takes (its limits); 0 while it has not said, when none is offered. */
    @Volatile var firstMessageLimit = 0
        private set

    /** Conversations New chat opened, listed while they are still empty. */
    private val started = HashSet<String>()

    // First messages and groups on their way, or whose answer was lost, by who they were for.
    private val unsureCreates: MutableSet<String> = java.util.concurrent.ConcurrentHashMap.newKeySet()

    // ---- Send later (the server keeps and sends it: scheduled.*) ----

    /**
     * Asks the server to keep [text] for [due] in what the list shows as [id], through [via]. Drawn at once as Scheduling…; the server's row, which every
     * device draws, replaces it. The draft goes, as a send's does: the words come back to it when the server will not keep them, and the stand-in is kept on
     * the phone until the server answers, so an app ended before then shows them again, not confirmed. [files] (protocol 37) go up when it is asked, and
     * come back to the composer with the words when the server will not keep them.
     */
    fun schedule(id: String, text: String, due: Instant, via: Member, replyTo: String?, files: List<OutgoingFile> = emptyList()) {
        scope.launch {
            val chatId = via.chatId ?: membersOf(id).first()
            sendLater.schedule(id, chatId, text, due, replyTo?.let { realOf(it) }, files)
        }
    }

    /** Words of a Send later the server would not keep, back in their conversation's draft: the list id and the whole draft now. An open composer takes them. */
    val wordsBack: SharedFlow<WordsBack> get() = drafts.wordsBack

    /** A notification or car reply that certainly did not go has left its words to be put in their draft (NotificationActions). */
    fun takeBackReplies() { scope.launch { returnReplies() } }

    private var repliesWaiting = false
    private val returningReplies = kotlinx.coroutines.sync.Mutex()

    // Each into its conversation's draft once that can be filed, safe on the phone before its record goes. Tried again as the list draws, as the account may not be known yet.
    // One pass at a time: two reading the same record would each add its words. Words written under another Messenger account wait for that account to come back.
    // Words the phone couldn't keep in their draft keep their record too, and are not given again until a reply comes or the app starts again.
    private suspend fun returnReplies() = returningReplies.withLock {
        val store = memory ?: return@withLock
        if (!pendingReady) return@withLock
        val kept = withContext(Dispatchers.IO) { synchronized(Pushed.gate) { runCatching { store.readReplies() }.getOrDefault(emptyList()) } }
        // The account judged just before each is filed, as filing one waits for the phone to keep it and the account can change meanwhile.
        val back = kept.mapNotNull { reply ->
            if (reply.messengerScope != null && reply.messengerScope != messengerScope) null else reply to drafts.giveBack(reply.chatId, reply.chatId, reply.text)
        }
        repliesWaiting = kept.size > back.count { it.second != DraftBack.NotFiled }
        val filed = back.filter { it.second == DraftBack.Kept }.map { it.first }
        if (filed.isEmpty()) return@withLock
        withContext(Dispatchers.IO) {
            synchronized(Pushed.gate) {
                // Read again: another may have come while this was filed.
                val now = runCatching { store.readReplies() }.getOrDefault(emptyList())
                runCatching { store.writeReplies(filed.fold(now) { left, reply -> left - reply }) }
            }
        }
        log("replies back in drafts count=${filed.size} waiting=${kept.size - filed.size}")
    }

    /** Cancels a kept message, or closes a stand-in's id for good (SendLater.cancel). */
    fun cancelScheduled(rowId: String) { sendLater.cancel(rowId) }

    /** Sends a kept message now, or tries a stand-in again (SendLater.sendNow). */
    fun sendScheduledNow(rowId: String) { sendLater.sendNow(rowId) }

    /** Takes a kept message back for the composer; null when it could not be (SendLater.edit). A caller gone first leaves the words in [listId]'s draft. */
    suspend fun editScheduled(rowId: String, listId: String): TakenBack? = sendLater.edit(rowId, listId)

    // ---- Hermes (accounts.hermes.newConversation, repeats.*; protocol 31) ----

    /**
     * Starts the Hermes thread [chatId] over on a fresh Hermes session: the scrollback stays, and the server's "New conversation" line marks where. Asked once;
     * an answer that never came is said, not asked again.
     */
    fun newHermesConversation(chatId: String) = scope.launch {
        if (!isHermes(chatId)) return@launch
        val operation = ProtocolSession.newOperationId()
        try {
            session.change(operation, Methods.HermesNewConversation, paramsOf(HermesChatParams(operation, chatId)), kotlinx.serialization.json.JsonElement.serializer())
            log("live hermes new conversation outcome=done")
        } catch (e: ServerRefused) {
            log("live hermes new conversation outcome=refused code=${e.error.code}")
            if (!e.error.done) noticeFlow.tryEmit(e.error.message.ifBlank { COULD_NOT_START_OVER })
        } catch (e: OutcomeUnknown) {
            log("live hermes new conversation outcome=unknown")
            noticeFlow.tryEmit(START_OVER_UNKNOWN)
        } catch (e: kotlinx.serialization.SerializationException) {
            // Done; only its answer could not be read.
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            noticeFlow.tryEmit(COULD_NOT_START_OVER)
        }
    }

    /**
     * Answers the command Hermes holds as the message [messageId] in the Hermes thread [chatId] (protocol 32): [approve] runs it once, otherwise it is denied.
     * Answers how the request stands after it, as the server said ([ApprovalState]), or null when nothing was settled: the server refused (its words shown)
     * or its answer never came (said, never asked again; the card shows how it stands once the server tells).
     */
    suspend fun answerHermesApproval(chatId: String, messageId: String, approve: Boolean): String? = withContext(scope.coroutineContext) {
        if (!isHermes(chatId)) return@withContext null
        val operation = ProtocolSession.newOperationId()
        val choice = if (approve) "once" else "deny"
        try {
            val answer = session.change(operation, Methods.HermesAnswerApproval, paramsOf(HermesApprovalParams(operation, chatId, messageId, approve)), HermesApprovalAnswer.serializer())
            log("live hermes approval choice=$choice outcome=done state=${answer.state.takeIf { s -> s.all { it in 'a'..'z' } } ?: "none"}")
            answer.state
        } catch (e: ServerRefused) {
            log("live hermes approval choice=$choice outcome=refused code=${e.error.code}")
            if (!e.error.done) noticeFlow.tryEmit(e.error.message.ifBlank { COULD_NOT_ANSWER })
            null
        } catch (e: OutcomeUnknown) {
            log("live hermes approval choice=$choice outcome=unknown")
            noticeFlow.tryEmit(ANSWER_UNKNOWN)
            null
        } catch (e: kotlinx.serialization.SerializationException) {
            null
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            noticeFlow.tryEmit(COULD_NOT_ANSWER)
            null
        }
    }

    /**
     * Asks the server to send [text] to the Hermes thread [chatId] on [days] (bit 0 Sunday) at [minute] after midnight, its time. True when it was made: its
     * row, which every device draws, follows. Refused, the server's words are shown; an answer lost is said, and never asked again (the row tells).
     */
    suspend fun createRepeat(chatId: String, text: String, days: Int, minute: Int): Boolean = withContext(scope.coroutineContext) {
        val operation = ProtocolSession.newOperationId()
        repeatChange(Methods.RepeatsCreate, operation, paramsOf(RepeatCreateParams(operation, chatId, text, days, minute)), REPEAT_NOT_MADE, REPEAT_CREATE_UNKNOWN)
    }

    /** Stops the repeat [id]; true when the server took it off. */
    suspend fun cancelRepeat(id: String): Boolean = withContext(scope.coroutineContext) {
        val operation = ProtocolSession.newOperationId()
        repeatChange(Methods.RepeatsCancel, operation, paramsOf(RepeatCancelParams(operation, id)), REPEAT_NOT_CANCELLED, REPEAT_CANCEL_UNKNOWN)
    }

    private suspend fun repeatChange(method: String, operation: String, params: kotlinx.serialization.json.JsonObject, failed: String, unknown: String): Boolean {
        val kind = method.substringAfter('.')
        return try {
            val answer = session.change(operation, method, params, RepeatAnswer.serializer())
            log("live repeat $kind outcome=${if (answer.status == RepeatStatus.Done) "done" else "refused"}")
            if (answer.status != RepeatStatus.Done) noticeFlow.tryEmit(answer.message?.ifBlank { null } ?: failed)
            answer.status == RepeatStatus.Done
        } catch (e: ServerRefused) {
            log("live repeat $kind outcome=refused code=${e.error.code}")
            if (!e.error.done) noticeFlow.tryEmit(e.error.message.ifBlank { failed })
            e.error.done
        } catch (e: OutcomeUnknown) {
            log("live repeat $kind outcome=unknown")
            noticeFlow.tryEmit(unknown)
            false
        } catch (e: kotlinx.serialization.SerializationException) {
            noticeFlow.tryEmit(unknown)
            false
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            noticeFlow.tryEmit(failed)
            false
        }
    }

    // The kept messages of the conversations [ids], from the server's rows and the stand-ins still waiting for theirs.
    private fun keptMessages(ids: List<String>, byId: Map<String, ChatSummary>, view: SharedView): List<Message> {
        val rows = view.scheduled.map { it.second }.filter { it.chatId in ids }
        // What is left to go: a message sent part of the way shows only the files and words that did not.
        val drawn = rows.mapNotNull { row -> kept(row.id, row.chatId, row.textLeft, row.due, row.replyToId, stateOf(row), byId[row.chatId], row.filesLeft) }
        val asked = sendLater.drawn(ids, rows).mapNotNull { s -> kept(s.rowId, s.chatId, s.text, s.due, s.replyTo, s.shown, byId[s.chatId], s.drawnFiles) }
        return (drawn + asked).sortedBy { it.scheduledFor }
    }

    private fun kept(
        id: String, chatId: String, text: String, due: Instant, replyTo: String?, state: Scheduled, chat: ChatSummary?, files: List<Pair<Int, ScheduledFile>>,
    ): Message? {
        chat ?: return null
        val message = messageOf(ChatMessage(id, chatId, chat.accountId, null, due, "", text, "text", isOutgoing = true, replyToId = replyTo,
            transport = chat.expectedTransport), chat) ?: return null
        // Each file as a sending message's is drawn: a photo's tile, a clip, a recording or a file's card, under an id of its own.
        val parts = files.mapNotNull { (place, file) ->
            messageOf(ChatMessage(id + SCHEDULED_PART + place, chatId, chat.accountId, null, due, "", null, "text", isOutgoing = true,
                attachments = listOf(scheduledAttachment(id, place, file)), transport = chat.expectedTransport), chat)?.copy(status = null)
        }
        return message.copy(scheduledFor = LocalDateTime.ofInstant(due, ZoneId.systemDefault()), scheduled = state, status = null, scheduledFiles = parts)
    }

    // ScheduledSendState and ScheduledSendReason, as .NET writes enums: numbers.
    private fun stateOf(row: ScheduledRow): Scheduled = when (row.state) {
        1 -> Scheduled.Sending
        2 -> when (row.reason) {
            // Not sent with no reason: held by a restore before its time (ServerRestore.HoldScheduled).
            0 -> Scheduled.NotSentRestored
            1 -> Scheduled.NotSentClosed
            2 -> Scheduled.NotSentOffline
            3 -> Scheduled.NotSentRefused
            4 -> Scheduled.NotSentLate
            5 -> Scheduled.NotSentAccount
            8 -> Scheduled.Unconfirmed
            else -> Scheduled.NotSent
        }
        else -> if (row.reason == 6) Scheduled.Scheduling else Scheduled.Waiting
    }

    /**
     * The service's own words for why [via] takes no [file] (attachments.filePermission), or null when it does. A server that cannot be asked is a
     * refusal too: unknown is unavailable.
     */
    suspend fun fileRefusal(id: String, via: Member, file: OutgoingFile): String? = outgoing.refusal(via.chatId ?: membersOf(id).first(), file)
    suspend fun fileRefusal(id: String, via: Member, file: AttachmentMeta): String? = outgoing.refusal(via.chatId ?: membersOf(id).first(), file)

    /**
     * Asks ahead what a send of [files] through [via] will need to know, while they wait in the composer: whether the service takes a caption on a lone
     * file, and whether it puts photos in one message. Send then shows its rows at once.
     */
    fun prepareFiles(id: String, via: Member, files: List<OutgoingFile>): Job? {
        if (files.isEmpty()) return null
        return scope.launch { outgoing.prepare(via.chatId ?: membersOf(id).first(), files) }
    }

    /** What a message offers (messages.actionOptions): reply, and which reactions can be added or taken away. Null when it cannot be asked now. */
    /**
     * Deletes [messageId] in what the list shows as [id], for this account or for everyone (messages.delete), once under its own operation; false, with
     * words saying why, when the service did not take it or did not say. Taken off here at once only for this account: for everyone, the service's own
     * copy says it was deleted.
     */
    /** What became of an edit: the service took it, certainly did not ([Refused], and the words stay to be fixed), or may have ([Unknown], never asked again). */
    enum class Edited { Done, Refused, Unknown }

    /** Changes the words of a message of this account's, once, under one operation (as the PC's edit): shown when the service has taken it, not before. Never made again by itself. */
    suspend fun editMessage(id: String, messageId: String, original: String?, text: String): Edited = withContext(confined) {
        val real = realOf(messageId)
        val chatId = membersOf(id).firstOrNull { member -> heldMessages(member).any { it.id == real } }
        log("live edit found=${chatId != null}")
        chatId ?: return@withContext Edited.Refused.also { noticeFlow.tryEmit(COULD_NOT_EDIT) }
        val operation = ProtocolSession.newOperationId()
        try {
            session.change(operation, Methods.MessagesEdit, paramsOf(EditParams(operation, chatId, real, original, text)), kotlinx.serialization.json.JsonElement.serializer())
            edited(chatId, real, text)
        } catch (e: ServerRefused) {
            if (e.error.done) edited(chatId, real, text) else {
                log("live edit outcome=refused code=${e.error.code}")
                noticeFlow.tryEmit(e.error.message.ifBlank { COULD_NOT_EDIT })
                Edited.Refused
            }
        } catch (e: OutcomeUnknown) {
            log("live edit outcome=unknown")
            noticeFlow.tryEmit((e.cause as? ServerRefused)?.error?.message?.ifBlank { null } ?: EDIT_UNKNOWN)
            Edited.Unknown
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            noticeFlow.tryEmit(COULD_NOT_EDIT)
            Edited.Refused
        }
    }

    private fun edited(chatId: String, messageId: String, text: String): Edited {
        log("live edit outcome=done")
        threadCopy.edit(chatId) { messages -> messages.map { if (it.id == messageId) it.copy(text = text, editedAt = Instant.now()) else it } }
        publish("edit")
        return Edited.Done
    }

    suspend fun deleteMessage(id: String, messageId: String, forEveryone: Boolean): Boolean = withContext(confined) {
        val real = realOf(messageId)
        val chatId = membersOf(id).firstOrNull { member -> heldMessages(member).any { it.id == real } }
        log("live delete everyone=$forEveryone found=${chatId != null}")
        chatId ?: return@withContext false
        val operation = ProtocolSession.newOperationId()
        // Shown at once: gone for this account, or drawn deleted for everyone as a service that keeps the row draws it. A refusal, or no answer, puts the message back as it was, and the server's copy says from there.
        val before = threadCopy.messagesOf(chatId)?.firstOrNull { it.id == real }
        threadCopy.edit(chatId) { messages ->
            if (forEveryone) messages.map { if (it.id == real) it.copy(isDeleted = true) else it } else messages.filter { it.id != real }
        }
        publish("delete")
        fun gone() {
            log("live delete outcome=done")
            if (!forEveryone) threadCopy.edit(chatId) { messages -> messages.filter { it.id != real } }
            publish("delete")
        }
        fun undo() {
            val was = before ?: return
            threadCopy.edit(chatId) { messages -> Pages.with(messages.filter { it.id != real }, was, order) }
            publish("delete_undone")
        }
        try {
            session.change(operation, Methods.MessagesDelete, paramsOf(DeleteParams(operation, chatId, real, forEveryone)), kotlinx.serialization.json.JsonElement.serializer())
            gone()
            true
        } catch (e: ServerRefused) {
            if (e.error.done) { gone(); true } else {
                log("live delete outcome=refused code=${e.error.code}")
                undo()
                noticeFlow.tryEmit(e.error.message.ifBlank { COULD_NOT_DELETE })
                false
            }
        } catch (e: OutcomeUnknown) {
            // Never sent again: whether it went shows in the conversation, as the server's copy says it.
            log("live delete outcome=unknown")
            undo()
            noticeFlow.tryEmit((e.cause as? ServerRefused)?.error?.message?.ifBlank { null } ?: DELETE_UNKNOWN)
            false
        } catch (e: CancellationException) {
            undo()
            throw e
        } catch (e: Exception) {
            undo()
            noticeFlow.tryEmit(COULD_NOT_DELETE)
            false
        }
    }

    suspend fun actionOptions(id: String, messageId: String): MessageActionOptions? = withContext(confined) {
        val real = realOf(messageId)
        val chatId = membersOf(id).firstOrNull { member -> heldMessages(member).any { it.id == real } } ?: return@withContext null
        // A Hermes thread takes no reply, reaction, edit or delete (the server refuses each by name): nothing is offered, and nothing asked.
        if (isHermes(chatId)) return@withContext MessageActionOptions()
        runCatching { session.read(Methods.MessagesActionOptions, paramsOf(MessageIdParams(chatId, real)), MessageActionOptions.serializer()) }.getOrNull()
            ?.also { offered[real] = it }
    }

    /** What the message menu was last told a message offers, by its real id: a reaction picked from that menu needs no second read before it shows. */
    private val offered = java.util.concurrent.ConcurrentHashMap<String, MessageActionOptions>()

    /** A reaction asked for and not yet in the service's copy, drawn over it until that copy's reactions change (or it fails, or [REACTING_MS] pass). */
    private class Reacting(val emoji: String, val remove: Boolean, val before: List<String>)
    private val reacting = java.util.concurrent.ConcurrentHashMap<String, Reacting>()

    private fun reactionsOf(message: ChatMessage): List<String>? {
        val asked = reacting[message.id] ?: return null
        val now = message.reactions.map { it.key }
        // The service's copy has moved since: it says what is there now.
        if (now != asked.before) { reacting.remove(message.id, asked); return null }
        return if (asked.remove) now - asked.emoji else now + asked.emoji
    }

    /**
     * Adds or takes away the person's own [emoji] on a message: shown at once, as the service's own copy will show it. [removeOnly] (the Reactions sheet's
     * tap) takes it away or does nothing: a second tap on a row still showing, answered with options read after the first removal went, would add it back.
     */
    fun react(id: String, messageId: String, emoji: String, removeOnly: Boolean = false) = scope.launch {
        val real = realOf(messageId)
        val chatId = membersOf(id).firstOrNull { member -> heldMessages(member).any { it.id == real } } ?: return@launch
        val options = offered.remove(real)
            ?: runCatching { session.read(Methods.MessagesActionOptions, paramsOf(MessageIdParams(chatId, real)), MessageActionOptions.serializer()) }.getOrNull()
            ?: return@launch
        // Only what the message offers: unknown is unavailable (a reaction a route cannot carry would reach the person as a text).
        // The person's own is taken away as the service wrote it, ❤ for a ❤️ picked.
        val mine = options.own(emoji)
        val remove = mine != null
        val key = mine ?: emoji
        if (removeOnly && !remove) return@launch
        if (!remove && !options.canAdd(emoji)) return@launch
        val before = heldMessages(chatId).firstOrNull { it.id == real }?.reactions?.map { it.key }.orEmpty()
        val asked = Reacting(key, remove, before)
        reacting[real] = asked
        publish(listOf(chatId), "react")
        val operationId = ProtocolSession.newOperationId()
        val went = try {
            session.change(operationId, Methods.MessagesReact, paramsOf(ReactParams(operationId, chatId, real, key, remove)), kotlinx.serialization.json.JsonElement.serializer())
            true
        } catch (e: CancellationException) {
            throw e
        } catch (e: ServerRefused) {
            if (!e.error.done) noticeFlow.tryEmit(e.error.message.ifBlank { COULD_NOT_REACT })
            e.error.done
        } catch (e: Exception) {
            // Lost on the way (OutcomeUnknown among them): the service's copy says whether it went.
            null
        }
        if (went == false) {
            log("live react outcome=refused")
            if (reacting.remove(real, asked)) publish(listOf(chatId), "react")
            return@launch
        }
        // Its copy normally follows within a second; one that never changes stops being drawn over.
        delay(REACTING_MS)
        if (reacting.remove(real, asked)) publish(listOf(chatId), "react")
    }

    // ---- The person's own settings, shared with the PC (the PC's MainWindow.ChatMenu does the same) ----

    private fun isMerge(id: String) = id.startsWith("merged:")
    private fun mergesKey() = profile?.let { SharedKeys.keyOf(it, SharedKeys.Merges, SharedKeys.MergesRow) }
    private fun labelsKey() = profile?.let { SharedKeys.keyOf(it, SharedKeys.Labels, SharedKeys.LabelsRow) }

    /** Makes a change to a shared row, says why it could not be made, and sends it. False when it was not made. [why]: for the diary's publish lines. */
    private fun writeShared(why: String = "shared", change: () -> Unit): Boolean {
        if (profile == null) { noticeFlow.tryEmit(NOT_READY); return false }
        try {
            change()
        } catch (e: EditRefused) {
            noticeFlow.tryEmit(e.message ?: SharedWriter.CHANGED_ELSEWHERE)
            return false
        }
        publish(why)
        scope.launch { writer.flush() }
        return true
    }

    private fun setMergeFields(id: String, fields: Map<String, JsonElement>) {
        val key = mergesKey() ?: return
        writer.change(key) { MergeEdits.set(it, id, fields, Instant.now()) }
    }

    /** Archives or brings back a conversation: a merge's own setting, Instagram's archive here (it cannot archive from here), or the service's archive. */
    fun setArchived(id: String, archived: Boolean) = scope.launch { archive(id, archived) }

    /**
     * Archives [id] or brings it back; false, with words saying why, when its service did not take it, so the screen never says a move was made that was
     * not (a Messenger chat shown back in the inbox while it stays in Messenger's archive).
     */
    suspend fun archive(id: String, archived: Boolean): Boolean = withContext(scope.coroutineContext) {
        if (isMerge(id)) return@withContext writeShared("archive") { setMergeFields(id, mapOf("Archived" to JsonPrimitive(archived))) }
        if (serviceOf(id)?.archivesHere == true) {
            return@withContext writeShared("archive") { writer.set(PreferenceRows.key(profile!!, id, "Archived"), if (archived) PreferenceRows.on(at = Instant.now().toEpochMilli()) else null) }
        }
        val operationId = ProtocolSession.newOperationId()
        try {
            val chat = session.change(operationId, Methods.ChatsSet, paramsOf(ChatSetParams(operationId, id, ChatSetting.Archived, archived)), ChatSummary.serializer())
            summaries.changedHere(id, chat)
            publish("archive")
            true
        } catch (e: ServerRefused) {
            noticeFlow.tryEmit(e.error.message.ifBlank { COULD_NOT_ARCHIVE })
            false
        } catch (e: OutcomeUnknown) {
            // The server's own words where it gave some ("Messenger didn't confirm the move").
            noticeFlow.tryEmit((e.cause as? ServerRefused)?.error?.message?.ifBlank { null } ?: ARCHIVE_UNKNOWN)
            false
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            noticeFlow.tryEmit(COULD_NOT_ARCHIVE)
            false
        }
    }

    /** Whether [id] can be deleted from here, as the PC offers Delete…: not a merge, and not Instagram, whose helper deletes nothing. */
    fun canDelete(id: String) = !isMerge(id) && serviceOf(id).let { it != Service.Instagram && it != Service.Hermes }

    /**
     * Deletes [id] from its service (chats.delete), asked once under its own operation, as the PC's Delete… does: Messenger takes its history on the server
     * with it, Google deletes it from the phone, Voice from the account. Gone, its labels go too (LabelStore.Forget). False, with words saying why, when it
     * was refused or its outcome is unknown; an unknown one is never asked again.
     */
    suspend fun deleteChat(id: String): Boolean = withContext(scope.coroutineContext) {
        if (!canDelete(id)) return@withContext false
        val operationId = ProtocolSession.newOperationId()
        log("live chat delete")
        try {
            session.change(operationId, Methods.ChatsDelete, paramsOf(ChatMutationParams(operationId, id)), kotlinx.serialization.json.JsonElement.serializer())
        } catch (e: ServerRefused) {
            if (!e.error.done) {
                log("live chat delete outcome=refused code=${e.error.code}")
                noticeFlow.tryEmit(e.error.message.ifBlank { COULD_NOT_DELETE_CHAT })
                return@withContext false
            }
        } catch (e: OutcomeUnknown) {
            log("live chat delete outcome=unknown")
            noticeFlow.tryEmit((e.cause as? ServerRefused)?.error?.message?.ifBlank { null } ?: DELETE_CHAT_UNKNOWN)
            return@withContext false
        } catch (e: CancellationException) {
            throw e
        } catch (e: kotlinx.serialization.SerializationException) {
            // Done, and only its answer could not be read.
        } catch (e: Exception) {
            noticeFlow.tryEmit(COULD_NOT_DELETE_CHAT)
            return@withContext false
        }
        log("live chat delete outcome=done")
        summaries.changedHere(id, null)
        threadCopy.forget(id, stale = false)
        labelsKey()?.let { key -> if (LabelEdits.book(replica[key]).assignments.containsKey(id)) writer.change(key) { LabelEdits.forget(it, id) } }
        publish("delete")
        scope.launch { writer.flush() }
        true
    }

    /** Not spam (or spam), on the service (chats.set Spam), as the PC's Not spam is; false, with words saying why, when it did not take it. */
    suspend fun setSpam(id: String, spam: Boolean): Boolean = withContext(scope.coroutineContext) {
        if (isMerge(id) || serviceOf(id).let { it == Service.Instagram || it == Service.Hermes }) return@withContext false
        val operationId = ProtocolSession.newOperationId()
        try {
            val chat = session.change(operationId, Methods.ChatsSet, paramsOf(ChatSetParams(operationId, id, ChatSetting.Spam, spam)), ChatSummary.serializer())
            summaries.changedHere(id, chat)
            publish("spam")
            true
        } catch (e: ServerRefused) {
            noticeFlow.tryEmit(e.error.message.ifBlank { COULD_NOT_CHANGE_SPAM })
            false
        } catch (e: OutcomeUnknown) {
            noticeFlow.tryEmit((e.cause as? ServerRefused)?.error?.message?.ifBlank { null } ?: SPAM_UNKNOWN)
            false
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            noticeFlow.tryEmit(COULD_NOT_CHANGE_SPAM)
            false
        }
    }

    /** Pins or unpins: a merge's own setting, or this device's pin with the conversation first in the pinned order (merges are not in the order). */
    fun setPinned(id: String, pinned: Boolean) = scope.launch {
        writeShared {
            if (isMerge(id)) setMergeFields(id, mapOf("Pinned" to JsonPrimitive(pinned)))
            else {
                val me = profile!!
                writer.set(PreferenceRows.key(me, id, "Pinned"), if (pinned) PreferenceRows.on() else PreferenceRows.off())
                val order = PreferenceRows.pinnedOrderKey(me)
                writer.set(order, PreferenceRows.pinnedOrder(replica[order], id, pinned))
            }
        }
    }

    /**
     * Keeps [bytes], a picture already cut down, as the photo of what [photoId] names (AvatarRows), on every device; null shows the service's picture
     * again, as the PC's Remove custom photo does. Last writer wins, as on the PC.
     */
    fun setPhoto(photoId: String, bytes: ByteArray?) = scope.launch {
        writeShared { writer.set(AvatarRows.key(profile!!, photoId), AvatarRows.value(bytes)) }
    }

    /** Gives what [nameId] names [name] on every device (NameRows); blank or null gives it back the service's name. Last writer wins, as on the PC. */
    fun setName(nameId: String, name: String?) = scope.launch {
        writeShared { writer.set(NameRows.key(profile!!, nameId), NameRows.value(name)) }
    }

    /**
     * Gives the merge [mergeId] the name [name] on every device: the merges row's Title, as the PC's Change custom name… on a merge (RenameMergeAsync).
     * A blank name changes nothing, as a merge has no service name to go back to. A name row left on the merge's own id goes in the same write, as on the
     * PC, so it can never stand over the new one.
     */
    fun renameMerge(mergeId: String, name: String) = scope.launch {
        val title = NameRows.value(name) ?: return@launch
        writeShared {
            setMergeFields(mergeId, mapOf("Title" to title))
            val leftover = NameRows.key(profile!!, AvatarRows.conversationId(mergeId))
            if (replica[leftover] != null) writer.set(leftover, null)
        }
    }

    /** Mutes until [until] (null: until unmuted), or unmutes; unmuting a mute the service reports sets that mute aside rather than deleting a row. */
    fun setMuted(id: String, muted: Boolean, until: Instant? = null) = scope.launch {
        writeShared {
            if (isMerge(id)) setMergeFields(id, mapOf("Muted" to JsonPrimitive(muted), "MutedUntil" to (until?.takeIf { muted }?.let { JsonPrimitive(it.toString()) } ?: JsonNull)))
            else {
                val key = PreferenceRows.key(profile!!, id, "Muted")
                val service = summaries[id]?.serviceMute?.takeIf { it.holdsAt(Instant.now()) }
                writer.set(key, when {
                    muted -> PreferenceRows.on(until = until?.toEpochMilli())
                    service != null -> PreferenceRows.off(setAside = service.key)
                    else -> null
                })
            }
        }
    }

    /** Marks a conversation unread on every device, or takes the mark off (reading it does too). */
    fun setMarkedUnread(id: String, unread: Boolean) = scope.launch {
        writeShared {
            if (isMerge(id)) setMergeFields(id, mapOf("MarkedUnread" to JsonPrimitive(unread)))
            else writer.set(PreferenceRows.key(profile!!, id, "MarkedUnread"), if (unread) PreferenceRows.on() else PreferenceRows.off())
        }
    }

    /** Remind me later at [until], or calls it off (null). A merge keeps it on its own row as well. */
    fun snooze(id: String, until: Instant?) = scope.launch {
        writeShared {
            val me = profile!!
            // The merge's own row first: it may refuse (the merge is gone), and then nothing is written.
            if (isMerge(id)) setMergeFields(id, mapOf("SnoozedUntil" to (until?.let { JsonPrimitive(it.toString()) } ?: JsonNull)))
            writer.set(PreferenceRows.snoozeKey(me, id), until?.let { PreferenceRows.snooze(me, id, it) })
        }
    }

    /** A new label, on [applyTo] straight away when it was made from a conversation. */
    fun createLabel(name: String, colour: String, applyTo: String?) = scope.launch {
        val id = UUID.randomUUID().toString().replace("-", "")
        writeShared { writer.change(labelsKey()!!) { LabelEdits.create(it, id, name, colour, applyTo) } }
    }

    fun renameLabel(labelId: String, name: String) = scope.launch { writeShared { writer.change(labelsKey()!!) { LabelEdits.rename(it, labelId, name) } } }

    fun recolourLabel(labelId: String, colour: String) = scope.launch { writeShared { writer.change(labelsKey()!!) { LabelEdits.recolour(it, labelId, colour) } } }

    fun deleteLabel(labelId: String) = scope.launch { writeShared { writer.change(labelsKey()!!) { LabelEdits.delete(it, labelId) } } }

    /** The service chosen in a merged conversation's Send using, kept in the merge for every device until something newer arrives elsewhere. */
    fun chooseRoute(mergeId: String, chatId: String) = scope.launch {
        val shown = shownOn(mergeId)
        writeShared { writer.change(mergesKey()!!) { MergeEdits.chooseRoute(it, mergeId, chatId, Instant.now(), shown) } }
    }

    /** "Always send with" [chatId] in merge [mergeId], or the pin taken off ([chatId] null). */
    fun pinRoute(mergeId: String, chatId: String?) = scope.launch {
        val shown = shownOn(mergeId)
        writeShared {
            writer.change(mergesKey()!!) {
                if (chatId != null) MergeEdits.pinRoute(it, mergeId, chatId, Instant.now()) else MergeEdits.unpinRoute(it, mergeId, Instant.now(), shown)
            }
        }
    }

    // What this phone shows on merge [mergeId]'s routes, as its route reads them (routeOf, MergedRoute.of): the messages or preview standing in for each,
    // and each list preview. A Send using choice made now counts from past them (MergedRoute.choiceTime).
    private fun shownOn(mergeId: String): List<ChatMessage> = shown(shared().merges.firstOrNull { it.id == mergeId }?.let(::textRoutesOf).orEmpty())
    private fun shown(routes: List<ChatSummary>): List<ChatMessage> = listedOf(routes).let { listed -> loadedOf(listed) + listed.mapNotNull { it.preview } }

    // An arrival lifts Instagram's archive here for good, as it does on the PC (LocalPreferenceChatReader.ArchivedHere): the row goes, so a reply sent afterwards, an outgoing preview newer
    // than the arrival, can't put the conversation back in Archived. The server leaves this to a client, and with the PC off nobody else would.
    private fun settleArchives(view: SharedView) {
        val me = profile ?: return
        val lifted = summaries.values.filter { chat ->
            serviceOf(chat.id)?.archivesHere == true && view.preference(chat.id, "Archived")?.takeIf { it.value }?.let { row -> row.at != null && arrivedSince(chat, row.at) } == true
        }
        if (lifted.isEmpty()) return
        lifted.forEach { writer.set(PreferenceRows.key(me, it.id, "Archived"), null) }
        scope.launch { writer.flush() }
    }

    private fun arrivedSince(chat: ChatSummary, archivedAt: Long): Boolean = ListState.arrivedSince(chat, archivedAt)

    /** Puts a label on what the list shows as [id], or takes it off. */
    fun setLabel(id: String, labelId: String, on: Boolean) = scope.launch { writeShared { writer.change(labelsKey()!!) { LabelEdits.set(it, id, labelId, on) } } }

    /** The labels there are, in the order they were made, for the screens to offer. */
    fun labels(): List<LabelRow> = shared().labels.labels

    /** The label ids what the list shows as [id] wears. */
    fun labelsOn(id: String): List<String> = shared().labels.assignments[id].orEmpty()

    /** How many conversations wear label [labelId], counted in the book as the PC counts them (LabelStore.CountUsing). */
    fun labelUses(labelId: String): Int = shared().labels.assignments.values.count { labelId in it }

    /** Merges [ids] (2 to 8 conversations, none merged) into one, titled [title] or by the first; their labels move to it. */
    fun merge(ids: List<String>, title: String) = scope.launch {
        val chats = ids.mapNotNull { summaries[it] }
        if (chats.size != ids.size || chats.any { !MergeEdits.canMerge(it) }) { noticeFlow.tryEmit(CANNOT_MERGE); return@launch }
        val mergeId = "merged:" + UUID.randomUUID().toString().replace("-", "")
        writeShared {
            // Labels move in their own row; a merge that could not be made after all (another device merged one of these first) hands them back,
            // as the PC does (SharedListChanges: MergesDropped.Unmade).
            writer.change(mergesKey()!!, dropped = { labelsKey()?.let { key -> writer.change(key) { LabelEdits.unmerge(it, mergeId, ids) } } }) {
                MergeEdits.create(it, mergeId, title, chats.map(MergeEdits::snapshot))
            }
            writer.change(labelsKey()!!) { LabelEdits.merge(it, mergeId, ids) }
        }
    }

    /** Adds [ids] to merge [mergeId]; their labels move to it. */
    fun addToMerge(mergeId: String, ids: List<String>) = scope.launch {
        val chats = ids.mapNotNull { summaries[it] }
        if (chats.size != ids.size || chats.any { !MergeEdits.canMerge(it) }) { noticeFlow.tryEmit(CANNOT_MERGE); return@launch }
        val shown = shownOn(mergeId)
        val addedShown = shown(chats.filter { !MergeEdits.isCall(it) && !it.isReadOnly })
        writeShared {
            // As a merge: conversations that could not be added after all take back copies of the labels they gave it.
            val handBack = { labelsKey()?.let { key -> writer.change(key) { row -> ids.fold(row) { book, added -> LabelEdits.copy(book, mergeId, added) } } } }
            writer.change(mergesKey()!!, dropped = { handBack() }) { MergeEdits.add(it, mergeId, chats.map(MergeEdits::snapshot), Instant.now(), shown, addedShown) }
            writer.change(labelsKey()!!) { LabelEdits.merge(it, mergeId, ids) }
        }
    }

    /** Takes [memberId] out of merge [mergeId] (two must stay); it keeps copies of the merge's labels. */
    fun removeFromMerge(mergeId: String, memberId: String) = scope.launch {
        // Its draft filed first, while the merge it was typed in still names a member for it.
        drafts.keep(mergeId)
        writeShared {
            writer.change(mergesKey()!!) { MergeEdits.remove(it, mergeId, memberId) }
            writer.change(labelsKey()!!) { LabelEdits.copy(it, mergeId, memberId) }
        }
    }

    /** Undoes merge [mergeId]: its conversations are listed on their own again, each with the merge's labels. */
    fun unmerge(mergeId: String) = scope.launch {
        // Its draft filed first, while the merge still names a member for it: with the merge gone, words typed in it would belong to nothing.
        drafts.keep(mergeId)
        val members = MergeEdits.memberIds(mergesKey()?.let { replica[it] }, mergeId)
        writeShared {
            writer.change(mergesKey()!!) { MergeEdits.unmerge(it, mergeId) }
            writer.change(labelsKey()!!) { LabelEdits.unmerge(it, mergeId, members) }
        }
    }

    /** The conversations of merge [mergeId], as the merge has them. */
    fun mergeMembers(mergeId: String): List<String> = MergeEdits.memberIds(mergesKey()?.let { replica[it] }, mergeId)

    /** The conversations listed on their own whose Google Voice person a merge holds: the PC refuses to merge them elsewhere (MergeEdits.VOICE_MERGED). */
    suspend fun mergedVoiceHistories(): Set<String> = withContext(confined) { MergeEdits.mergedVoiceHistories(shared().merges, summaries.values) }

    suspend fun mergeOptions(id: String): List<MergeOption> = withContext(confined) {
        val view = shared()
        val anchor = view.merges.firstOrNull { it.id == id }?.let { MergeEdits.displayMembers(it, summaries) }
            ?: listOfNotNull(summaries[id])
        val merged = view.merges.flatMap { it.members }.map { it.id }.toSet() + MergeEdits.mergedVoiceHistories(view.merges, summaries.values)
        val candidates = MergeSuggestions.candidates(anchor, summaries.values, merged)
        val hints = MergeSuggestions.find(anchor, candidates)
        log("live merge suggestions candidates=${candidates.size} offered=${hints.size} phone=${hints.count { it.kind == MergeMatch.SamePhone }} name=${hints.count { it.kind == MergeMatch.SameName }} similar=${hints.count { it.kind == MergeMatch.SimilarName }}")
        val reasons = hints.associate { it.chat.id to it.kind.reason }
        val rank = hints.mapIndexed { index, hint -> hint.chat.id to index }.toMap()
        val drawn = published.value.associateBy { it.id }
        candidates.sortedWith(compareBy<ChatSummary> { rank[it.id] ?: Int.MAX_VALUE }.thenBy { it.title.lowercase(java.util.Locale.ROOT) })
            .mapNotNull { summary ->
                val chat = drawn[summary.id] ?: memberOf(summary)?.let { member -> Chat(
                    summary.id, summary.title, peopleOf(summary), listOf(member), messages = listOfNotNull(summary.preview?.let { messageOf(it, summary) }), canMerge = true,
                    archived = archivedOf(summary, view), searchNames = MergeSuggestions.others(summary).flatMap { listOfNotNull(it.displayName, it.username) },
                    searchPhones = MergeSuggestions.others(summary).mapNotNull { it.phone },
                ) } ?: return@mapNotNull null
                MergeOption(chat, reasons[summary.id], MergeSuggestions.phonesDiffer(anchor + summary))
            }
    }


    // ---- Drafts ----

    /** The words being written in what the list shows as [id], and the message they answer: shown at once, and shared once typing pauses. */
    fun setDraft(id: String, text: String, reply: DraftReply? = null, route: ComposerRoute? = null) = scope.launch { drafts.set(id, text, reply, route) }

    /** What merge [mergeId]'s composer sends with changed to [route] (Drafts.route). */
    fun composerRoute(mergeId: String, route: ComposerRoute) = scope.launch { drafts.route(mergeId, route) }

    /** Shares the draft of [id] now (Drafts.keep). */
    fun keepDraft(id: String) = scope.launch { drafts.keep(id) }

    /** [id]'s composer is on no screen now (Drafts.left). */
    fun composerLeft(id: String) = scope.launch { drafts.left(id) }

    // ---- Pictures ----

    /** A picture this phone sent, drawn from its own bytes until the server's copy is drawn. */
    fun ownPicture(picture: Picture): ByteArray? = pixels.own(picture)

    /** A message's picture from the server, a chunk at a time ([inline]: the smaller copy a conversation draws). Null when it cannot be read now. */
    // Off the main thread whoever asks: each chunk is JSON and Base64 to unpack.
    suspend fun picture(picture: Picture, inline: Boolean): ByteArray? = withContext(Dispatchers.IO) {
        // A photo chosen on a device is its shared row's, not the server's media (AvatarRows).
        if (AvatarRows.isRowSource(picture.key)) AvatarRows.keyOfSource(picture.key).takeIf { it.startsWith(AvatarRows.CATEGORY + ":") }?.let { AvatarRows.bytesOf(replica[it]) }
        else pixels.picture(picture, inline)
    }

    /** A message's file into [into] (OwnPixels.download). False when it could not be read whole; nothing partial is left behind. */
    suspend fun download(media: Picture, into: java.io.File, save: Boolean): Boolean = pixels.download(media, into, save)

    // ---- What the screens draw ----

    // One view for as long as the rows (and whose they are) stay as they were: made anew, each call would copy every shared row and decode the merges
    // row again, and the list asks for it many times a publish.
    private class SharedAt(val version: Long, val profile: String?, val scope: String?, val view: SharedView)
    @Volatile private var sharedAt: SharedAt? = null

    private fun shared(): SharedView {
        val me = profile
        val owner = messengerScope
        sharedAt?.let { if (it.version == replica.version && it.profile == me && it.scope == owner) return it.view }
        val (version, rows) = replica.versioned()
        return SharedView(rows, me, owner).also { sharedAt = SharedAt(version, me, owner, it) }
    }

    private fun realOf(shownId: String) = shownAs[shownId] ?: shownId

    /** Unread as the list shows it (ListState.unread), with this phone's reads not yet told. */
    private fun effectiveUnread(chat: ChatSummary?, view: SharedView? = null): Int = chat?.let { reads.unread(it, view) } ?: 0

    /** The unread count alone, read here or not, without a mark as unread. */
    private fun unreadCountOf(chat: ChatSummary, view: SharedView?): Int = reads.unreadCount(chat, view)

    // Muted as the PC's LocalPreferenceChatReader decides it: this device's mute (timed or not), or the service's own, unless that very mute was set
    // aside here (a Muted row that is off and names it).
    private fun mutedOf(chat: ChatSummary, view: SharedView, now: Instant): Boolean {
        val row = view.preference(chat.id, "Muted")
        if (row?.value == true && (row.until == null || row.until > now.toEpochMilli())) return true
        val service = chat.serviceMute
        if (service != null) return service.holdsAt(now) && !(row?.value == false && row.until == service.key)
        return chat.isMuted
    }

    private fun archivedOf(chat: ChatSummary, view: SharedView): Boolean = ListState.archived(chat, view)

    // What one publishing draws every row from: the shared rows as they are now, and what follows from them for the whole list.
    private inner class Drawing(val view: SharedView) {
        val now: Instant = Instant.now()
        val merges = view.merges.map { it.copy(members = MergeEdits.displayMembers(it, summaries)) }
        val merged = merges.flatMap { m -> m.members.map { it.id } }.toSet()
        private val labelsById = view.labels.labels.associateBy { it.id }
        val order = view.pinnedOrder
        fun labelsOf(id: String) = view.labels.assignments[id].orEmpty().mapNotNull { labelsById[it] }.map { Label(it.name, colourOf(it.color)) }
        // [chat] is drawn through NameRows.named, so a name given to it is already its title; customName says so.
        fun memberFor(chat: ChatSummary) = memberOf(chat)?.copy(blocked = blocked[chat.id] ?: if (chat.isReadOnly || MergeEdits.isCall(chat)) CANNOT_REPLY else null,
            customName = view.name(AvatarRows.idOf(chat)) != null)
        /** The id the list shows a provider conversation (or a merge) under. */
        fun listIdOf(id: String) = if (id in merged) merges.first { m -> m.members.any { it.id == id } }.id else id
    }

    /**
     * The whole list again, from everything held. A row that comes out the same as the one published before is that very object, and so is each message
     * that did not change ([same]): the screens skip what has not changed. [why]: a short fixed word for what asked for it, counted in the perf line and
     * said in the diary's lines on what changed.
     */
    private fun publish(why: String = "other") {
        // Nothing until there is a list (kept, or the first page): the shared rows come first now, and a merge drawn from them alone would show a
        // conversation with none of its unread or newest message, and none of the others beside it.
        if (!summaries.hasList) return
        val began = System.nanoTime()
        // Every row is drawn now, those owed to a live event's coming publish too.
        owedRows.clear()
        val drawing = Drawing(shared())
        reads.settle(drawing.view, profile)
        settleArchives(drawing.view)
        if (repliesWaiting) { repliesWaiting = false; scope.launch { returnReplies() } }
        sendLater.settleByRows { drawing.view.scheduled }
        val before = published.value.associateBy { it.id }
        val noting = Noting()
        val chats = ArrayList<Chat>()
        for (merge in drawing.merges) drawMerge(merge, drawing)?.let { chats += noting.row(before[it.id], it) }
        for (chat in summaries.values) {
            if (chat.id in drawing.merged) continue
            drawChat(chat, drawing)?.let { chats += noting.row(before[it.id], it) }
        }
        buildOpenRows(chats)
        published.value = chats
        publishSaved(drawing.view)
        noteNewest()
        // Timed before the diary's lines, whose comparing and writing are no part of publishing.
        val took = System.nanoTime() - began
        noting.said(why, before.size, chats)
        publishTimes.add(took, chats.size, why)
    }

    /**
     * Only the rows of [changed] (provider conversations, or what the list shows), each in its place, for a change that touches nothing else: a draft, a
     * message or a receipt, typing. A row that would come or go, and anything before a list has been published, is the whole list ([publish]).
     */
    private fun publish(changed: Collection<String>, why: String = "other") {
        val before = published.value
        if (before.isEmpty() || changed.isEmpty()) return publish(why)
        if (!summaries.hasList) return
        val began = System.nanoTime()
        val drawing = Drawing(shared())
        reads.settle(drawing.view, profile)
        settleArchives(drawing.view)
        if (repliesWaiting) { repliesWaiting = false; scope.launch { returnReplies() } }
        sendLater.settleByRows { drawing.view.scheduled }
        // An inferred Voice member can join or leave a merge as its row arrives, changes person, becomes spam or is deleted.
        // Rebuild both sides when its display owner changed, rather than leaving a duplicate standalone row or a stale merged preview.
        for (source in changed) {
            val oldOwner = before.firstOrNull { it.id == source || source in it.sourceChatIds || it.members.any { member -> member.chatId == source } }?.id
            if (oldOwner != null && oldOwner != drawing.listIdOf(source)) return publish(why)
        }
        val next = ArrayList(before)
        val noting = Noting()
        for (listId in changed.mapTo(LinkedHashSet()) { drawing.listIdOf(it) }) {
            val index = next.indexOfFirst { it.id == listId }
            val merge = drawing.merges.firstOrNull { it.id == listId }
            val drawn = if (merge != null) drawMerge(merge, drawing) else summaries[listId]?.takeIf { listId !in drawing.merged }?.let { drawChat(it, drawing) }
            if ((index < 0) != (drawn == null)) return publish(why)
            if (index >= 0) next[index] = noting.row(next[index], drawn!!)
        }
        buildOpenRows(next)
        published.value = next
        publishSaved(drawing.view)
        noteNewest()
        // Timed before the diary's lines, as publish() is. No row comes or goes here.
        val took = System.nanoTime() - began
        noting.said(why, before.size, null)
        publishOneTimes.add(took, next.size, why)
    }

    /** The open conversation's thread rows, built for [row], the very row published (InboxStore.thread). */
    internal class OpenRows(val row: Chat, val rows: List<com.wrenchware.messages.ui.conversation.ThreadRow>)

    /** Set before the list it belongs to is published, so the screen finds the rows for the row it reads, or for a newer one and builds its own. */
    @Volatile internal var openRows: OpenRows? = null
        private set

    // The open conversation's rows, built here rather than on the main thread as it draws (1000 messages take 4.7 ms of its frame on the emulator).
    // A row whose thread draws the same messages as before (a draft, an unread count) keeps the rows built for it.
    private fun buildOpenRows(list: List<Chat>) {
        val row = visible?.let { id -> list.firstOrNull { it.id == id } }
        val was = openRows
        openRows = when {
            row == null -> null
            was?.row === row -> was
            was != null && was.row.id == row.id && was.row.messages === row.messages && was.row.loaded == row.loaded &&
                was.row.threadLeavesOut == row.threadLeavesOut && was.row.group == row.group && was.row.merged == row.merged -> OpenRows(row, was.rows)
            else -> OpenRows(row, com.wrenchware.messages.ui.conversation.buildRows(ThreadCopy.thread(row)))
        }
    }

    // ---- What the diary says of rows and the open thread changing: where the screen shows one version and swaps to another ----

    /** List ids whose newest message, as last published, came from a conversation held: the one source a published row cannot say of itself ([rowSource]). */
    private val heldRows = HashSet<String>()

    /** The conversation close() is taking off the screen, while it draws it for the last time. */
    private var leaving: String? = null

    /**
     * What one publishing changed, for the diary: which rows' newest message now comes from somewhere else, and how the conversation on screen changed.
     * Only rows drawn anew are looked at, by identity ([same] hands the rest back as they were): over ten thousand rows each costs a check and no more.
     */
    private inner class Noting {
        private var matched = 0
        private val moved = ArrayList<Pair<Chat, Chat>>()

        /** [same], noting a row that changed. A new row says nothing, but is marked when it draws from a conversation held. */
        fun row(old: Chat?, new: Chat): Chat {
            val row = same(old, new)
            if (old == null) {
                // Looked at only when its newest message's conversation is held: the first publishing is every row new.
                val chatId = row.messages.lastOrNull { it.scheduledFor == null }?.chatId
                if (chatId != null && threadCopy.holds(chatId) && rowSource(row) == HELD) heldRows += row.id else if (heldRows.isNotEmpty()) heldRows -= row.id
            } else {
                matched++
                if (row !== old) moved += old to row
            }
            return row
        }

        /** Writes what changed, after the list is handed over. [listed]: the whole list, when rows can have left it ([before] rows were published). */
        fun said(why: String, before: Int, listed: List<Chat>?) {
            if (listed != null && matched < before && heldRows.isNotEmpty()) heldRows.retainAll(listed.mapTo(HashSet()) { it.id })
            if (moved.isEmpty()) return
            val sources = HashMap<String, Int>()
            for ((old, new) in moved) {
                val from = if (old.id in heldRows) HELD else rowSource(old, held = false)
                val to = rowSource(new)
                if (to == HELD) heldRows += new.id else heldRows -= new.id
                if (from != to) "$from>$to".let { sources[it] = (sources[it] ?: 0) + 1 }
            }
            if (sources.isNotEmpty()) log(ThreadLines.sourceLine(why, sources))
            for (shownId in listOfNotNull(visible, leaving).distinct()) {
                val (old, new) = moved.firstOrNull { it.second.id == shownId } ?: continue
                thread(old, new, why)
            }
        }
    }

    // The conversation on screen drawn anew: how its thread changed, a stretch it is missing, and the service a merge now sends through.
    private fun thread(old: Chat, new: Chat, why: String) {
        val sinceOpen = threadCopy.sinceOpened(new.id)
        ThreadLines.compare(old, new)?.let { change ->
            if (ThreadLines.worthWriting(change, why)) log(ThreadLines.line(change, why, ThreadLines.serviceWord(new), sinceOpen))
        }
        ThreadLines.gapOf(new)?.let { gap -> if (gap != ThreadLines.gapOf(old)) log(ThreadLines.gapLine(gap, why)) }
        ThreadLines.routeLine(old, new, why, new.sourceChatIds.count(threadCopy::isStale))?.let(log)
    }

    /**
     * Where a row's newest message (scheduled ones aside) comes from: the service's summary standing in for it (snippet), a send on its way, a call record,
     * a conversation held, or the summary's own copy under the message's id (summary). [held]: already known, for the row as published before, whose
     * conversation may have gone since; looked up now otherwise.
     */
    private fun rowSource(chat: Chat, held: Boolean? = null): String {
        val newest = chat.messages.lastOrNull { it.scheduledFor == null } ?: return "none"
        val real = newest.sourceId ?: newest.id
        val chatId = newest.chatId
        return when {
            real.startsWith("local:") -> "send"
            ThreadLines.standIn(newest) -> "snippet"
            chatId != null && callPreview(chatId) != null -> "call"
            held ?: (chatId != null && threadCopy.messagesOf(chatId)?.asReversed()?.any { it.id == real } == true) -> HELD
            else -> "summary"
        }
    }

    // A keystroke changes the draft of what the list shows as [id] and nothing else: only its words and reply are worked out again, the row's messages
    // (a long history's thousand) left as they are.
    private fun publishDraft(id: String) {
        val before = published.value
        val index = before.indexOfFirst { it.id == id }
        if (index < 0) return publish(listOf(id), "draft")
        val began = System.nanoTime()
        val view = shared()
        val members = membersOf(id)
        val old = before[index]
        val draft = drafts.shown(id, view, members)
        val row = old.copy(draft = draft.text, draftReply = draft.reply)
        if (row != old) {
            val next = ArrayList(before).also { it[index] = row }
            buildOpenRows(next)
            published.value = next
        }
        publishOneTimes.add(System.nanoTime() - began, before.size, "draft")
    }

    // The row as published before when nothing in it changed; otherwise the new row, holding every message that did not change as the object it was.
    private fun same(old: Chat?, new: Chat): Chat {
        if (old == null) return new
        val messages = sameMessages(old.messages, new.messages)
        val row = if (messages === new.messages) new else new.copy(messages = messages)
        return if (row == old) old else row
    }

    private fun sameMessages(old: List<Message>, new: List<Message>): List<Message> {
        if (old.isEmpty() || new.isEmpty()) return new
        val held = HashMap<String, Message>(old.size * 2)
        for (message in old) held[message.id] = message
        var unchanged = old.size == new.size
        val out = ArrayList<Message>(new.size)
        for ((i, message) in new.withIndex()) {
            val was = held[message.id]
            val kept = if (was != null && was == message) was else message
            if (unchanged && old[i] !== kept) unchanged = false
            out += kept
        }
        return if (unchanged) old else out
    }

    private fun drawMerge(merge: MergeRow, drawing: Drawing): Chat? = with(drawing) {
        val members = merge.members.map { NameRows.named(it, view) }
        val copy = threadCopy.draw(members, merge = true, connected, ::callPreview)
        val messages = mergedMessages(members.map { it.id }, members, view, copy.messages, lifecycle.take(copy.messages, aliases, MATCH_WINDOW))
        if (messages.isEmpty()) return null
        // Call records and read-only conversations are never a route; with nothing else, the members are listed and none takes a message.
        val routing = members.filter { !MergeEdits.isCall(it) && !it.isReadOnly }
        // In the services' own order, as the PC's picker lists them: which one a message goes by is the answer's (MergedRoute), not the first's.
        val routes = routing.mapNotNull { memberFor(it) }.sortedBy { it.service.ordinal }
        val route = routeOf(merge, routing)
        // Call records older than what the texts are read through are not counted, nor answered calls (ShownUnread.quietCall), as on the PC.
        val through = MergeEdits.readThrough(members, { it in summaries }) { unreadCountOf(it, view) }
        val draft = drafts.shown(merge.id, view, members.map { it.id })
        val photoId = AvatarRows.conversationId(merge.id)
        val photo = view.avatar(photoId) as? AvatarRows.Choice.Photo
        Chat(
            id = merge.id,
            title = merge.title,
            // The merge wears the first face any member has: a member with none (a folded-in Google Voice call record) would otherwise leave
            // the merge showing an initial.
            people = members.flatMap { peopleOf(it) }.let { all -> listOfNotNull(all.firstOrNull { it.face != null } ?: all.firstOrNull()) }
                .let { if (photo != null) withPhoto(it, photoId, photo) else it },
            photoId = photoId,
            customPhoto = photo != null,
            members = routes.ifEmpty { members.mapNotNull { memberFor(it)?.copy(blocked = CANNOT_REPLY) } },
            // Only beside routes: with none, every member is already in the list above. A person's many call records are one number.
            callOnly = if (routes.isEmpty()) emptyList() else {
                val routed = routes.mapNotNull { it.chatId }.toSet()
                val numbers = routes.map { MergeSuggestions.phoneKey(it.phone) ?: it.phone }.toSet()
                members.filter { it.id !in routed }.mapNotNull { memberFor(it)?.copy(blocked = null) }
                    .filter { !it.phone.isNullOrBlank() && (MergeSuggestions.phoneKey(it.phone) ?: it.phone) !in numbers }
                    .distinctBy { MergeSuggestions.phoneKey(it.phone) ?: it.phone }
            },
            labels = labelsOf(merge.id),
            pinned = merge.pinned,
            snoozed = merge.snoozedUntil?.isAfter(now) == true || view.snooze(merge.id)?.isAfter(now) == true,
            snoozedUntil = listOfNotNull(merge.snoozedUntil, view.snooze(merge.id)).filter { it.isAfter(now) }.maxOrNull(),
            muted = merge.muted && (merge.mutedUntil == null || merge.mutedUntil.isAfter(now)),
            archived = merge.archived,
            unread = members.filter { !it.isSpam && !ShownUnread.quietCall(it) && !MergeEdits.settled(it, through) }.sumOf { effectiveUnread(it, view) } + if (merge.markedUnread) 1 else 0,
            markedUnread = merge.markedUnread,
            draft = draft.text,
            draftReply = draft.reply,
            messages = messages,
            sendNotes = lifecycle.notesOf(members.map { it.id }, view),
            pinRank = order.indexOf(merge.id).takeIf { it >= 0 } ?: Int.MAX_VALUE,
            canArchive = true,
            threadLeavesOut = copy.leftOut,
            loaded = copy.loaded,
            fresh = copy.fresh,
            loadFailed = copy.failed,
            olderAvailable = copy.olderAvailable,
            pinnedRoute = merge.pinnedRoute?.chatId,
            route = route,
            routeWait = routeLooks.wait(merge.id, route, threadCopy.readBackTo(members.map { it.id }, { callPreview(it) != null }, { summaries[it]?.preview }),
                canLook = reachable),
            pinnedAt = merge.pinnedRoute?.pinnedAt,
            sourceChatIds = members.map { it.id },
            searchNames = members.flatMap { listOf(it.title) + MergeSuggestions.others(it).flatMap { p -> listOfNotNull(p.displayName, p.username) } }.distinct(),
            searchPhones = members.flatMap { MergeSuggestions.others(it).mapNotNull { p -> p.phone } }.distinct(),
            typing = typingNotes.shown(members, now)?.let(::personOf),
            typingStatus = typingNotes.shown(members, now)?.let { typingLine(it.who) },
        )
    }

    // The first face as [photo], the one it had kept behind it for when the photo cannot be read.
    private fun withPhoto(people: List<com.wrenchware.messages.model.Person>, id: String, photo: AvatarRows.Choice.Photo) =
        people.mapIndexed { i, person -> if (i == 0) person.copy(face = AvatarRows.faceOf(id, photo, person.face)) else person }

    private fun drawChat(source: ChatSummary, drawing: Drawing): Chat? = with(drawing) {
        // Named on any device (NameRows): the title, and the people's names above what they write.
        val chat = NameRows.named(source, view)
        val member = memberFor(chat) ?: return null
        val copy = threadCopy.draw(listOf(chat), merge = false, connected, ::callPreview)
        val messages = mergedMessages(listOf(chat.id), listOf(chat), view, copy.messages, lifecycle.take(copy.messages, aliases, MATCH_WINDOW))
        // A Hermes profile's thread is listed before anything is said in it: it is where the person starts.
        if (messages.isEmpty() && chat.id !in started && !isHermes(chat.id)) return null
        // A photo chosen on any device (AvatarRows): a group drawn from its members' faces wears it as its own picture, anything else as its face.
        val draft = drafts.shown(chat.id, view, listOf(chat.id))
        val photoId = AvatarRows.idOf(chat)
        val photo = view.avatar(photoId) as? AvatarRows.Choice.Photo
        val people = peopleOf(chat)
        val asGroup = chat.isGroup && people.size > 1
        val picture = groupPictureOf(chat)
        Chat(
            id = chat.id,
            title = chat.title,
            people = if (photo != null && !asGroup) withPhoto(people, photoId, photo) else people,
            members = listOf(member),
            group = chat.isGroup,
            picture = if (photo != null && asGroup) AvatarRows.faceOf(photoId, photo, picture) else picture,
            photoId = photoId,
            customPhoto = photo != null,
            nameId = photoId,
            customName = view.name(photoId) != null,
            labels = labelsOf(chat.id),
            pinned = view.preference(chat.id, "Pinned")?.value ?: false,
            snoozed = view.snooze(chat.id)?.isAfter(now) == true,
            snoozedUntil = view.snooze(chat.id)?.takeIf { it.isAfter(now) },
            muted = mutedOf(chat, view, now),
            archived = archivedOf(chat, view),
            unread = effectiveUnread(chat, view),
            markedUnread = chat.isMarkedUnread || view.preference(chat.id, "MarkedUnread")?.value == true,
            draft = draft.text,
            draftReply = draft.reply,
            messages = messages,
            sendNotes = lifecycle.notesOf(listOf(chat.id), view),
            spam = chat.isSpam,
            pinRank = order.indexOf(chat.id).takeIf { it >= 0 } ?: Int.MAX_VALUE,
            // Every service archives: Instagram on this device's shared row.
            canArchive = true,
            // Worked out here, on the inbox's thread, once for the whole list (a merge picker asking for each row would be seconds of work).
            canMerge = MergeEdits.canMerge(chat),
            searchNames = MergeSuggestions.others(chat).flatMap { listOfNotNull(it.displayName, it.username) },
            searchPhones = MergeSuggestions.others(chat).mapNotNull { it.phone },
            threadLeavesOut = copy.leftOut,
            loaded = copy.loaded,
            fresh = copy.fresh,
            loadFailed = copy.failed,
            olderAvailable = copy.olderAvailable,
            typing = typingNotes.shown(listOf(chat), now)?.let(::personOf),
            typingStatus = typingNotes.shown(listOf(chat), now)?.let { typingLine(it.who) },
            repeats = if (isHermes(chat.id)) view.repeats.map { it.second }.filter { it.chatId == chat.id }.sortedBy { it.minute } else emptyList(),
            quietCall = ShownUnread.quietCall(chat),
        )
    }

    // The saved messages of the accounts signed in now, as the PC's Saved Messages lists them; a message is also known by the id its row is shown under.
    private val savedReader = SavedRows.Reader()

    private fun publishSaved(view: SharedView) {
        val rows = view.saved(savedScopes, savedReader)
        if (rows.isEmpty() && savedState.value.items.isEmpty()) return
        val shown = shownAs.entries.groupBy({ it.value }, { it.key })
        val items = rows.mapNotNull { row ->
            val message = messageOf(row.message, row.chat) ?: return@mapNotNull null
            com.wrenchware.messages.model.SavedItem(row.key, row.chat.id, row.chat.title, message, row.savedAt)
        }
        val ids = rows.flatMap { row -> (listOf(row.message.id) + shown[row.message.id].orEmpty()).map { "${row.chat.id}\n$it" } }.toSet()
        savedState.value = com.wrenchware.messages.model.SavedList(items, ids)
    }

    /**
     * Stars or unstars a message, in the PC's Saved Messages row (SavedRows): starring writes the row only where there is none (a message already saved, on
     * any device, is done), unstarring deletes it. The account's scope is the one the server names now; without one it cannot be filed, as on the PC.
     */
    fun setSaved(id: String, messageId: String, on: Boolean) = scope.launch {
        val real = realOf(messageId)
        val chatId = membersOf(id).firstOrNull { member -> heldMessages(member).any { it.id == real } }
        val chat = chatId?.let { summaries[it] ?: shared().merges.flatMap { m -> m.members }.firstOrNull { m -> m.id == it } }
        val message = chatId?.let { heldMessages(it).firstOrNull { m -> m.id == real } }
        val savedScope = chat?.let { SavedRows.scopeFor(it, savedScopes) }
        log("live saved on=$on found=${message != null} scoped=${savedScope != null}")
        if (chat == null || message == null || savedScope == null) { noticeFlow.tryEmit(SavedRows.FAILED); return@launch }
        val key = SavedRows.key(savedScope, chat.id, real)
        if (on) {
            SavedRows.refusal(savedScope, chat, message)?.let { noticeFlow.tryEmit(it); return@launch }
            writer.create(key, SavedRows.value(savedScope, chat, message, Instant.now()))
        } else writer.set(key, null)
        publish("saved")
        writer.flush()
    }

    /** Unstars a saved message by its row, from Saved Messages, whether or not its conversation is loaded. */
    fun unsave(key: String) = scope.launch {
        if (!key.startsWith(SavedRows.CATEGORY + ":")) return@launch
        writer.set(key, null)
        publish("saved")
        writer.flush()
    }

    // The newest message the list shows, to say when an opening first brought a newer one onto the screen (Opening's "newest" step).
    private var shownNewest: Instant? = null
    private var newestSaidFor = -1

    private fun noteNewest() {
        val newest = summaries.values.maxOfOrNull { it.preview?.timestamp ?: Instant.EPOCH } ?: return
        val before = shownNewest
        if (before != null && newest <= before) return
        shownNewest = newest
        if (before == null || newestSaidFor == Opening.count) return
        newestSaidFor = Opening.count
        log(Opening.line("newest"))
    }

    // The messages of one or more provider conversations in reading order (time, then sort key, then id, as MergedChatReader merges them), the
    // newest known one standing in for a conversation not opened yet, and the sends still on their way after them.
    // A merge's route (MergedRoute) over what its screen shows: the messages read for each of [routes], or for a member not opened yet the list's
    // preview standing in for it (a sent one there is the last sent on a cold open), and this phone's sends not settled. A pin whose
    // service waits on sign-in is passed over (SignInWaits).
    private fun routeOf(merge: MergeRow, routes: List<ChatSummary>): MergedRoute? = routeAndLoaded(merge, routes).first

    // The route and the messages it was judged from.
    private fun routeAndLoaded(merge: MergeRow, routes: List<ChatSummary>): Pair<MergedRoute?, List<ChatMessage>> {
        val ids = routes.map { it.id }.toSet()
        val listed = listedOf(routes)
        val loaded = loadedOf(listed)
        return MergedRoute.of(merge, listed, { signIns.waits(it.id) }, loaded,
            pending.filter { it.chatId in ids }.map { MergedSending(it.chatId, it.at, refused = it.status == Status.Failed) }) to loaded
    }

    /**
     * Where an opened merge sends, looked for further back while older pages can still change it (the PC's MergedRoute.ChooseAsync): its first pages
     * can be all the person's own, while where they last wrote is on an older page of another member. Only after [pagesCame] (every member's page came on
     * this connection, so the server holds each), on that one connection and while the person is looking ([looking]), from the server's copy alone
     * (heldOnly, protocol 33), never from a service, and not at all from a server older than that. Until it ends, a route from the previews is not one to
     * send by, and one it could not settle is the person's to pick (RouteLooks, as the PC waits); [look] is the visit it ends for.
     */
    private suspend fun lookBack(id: String, pagesCame: Boolean, looking: () -> Boolean, look: Long) {
        if (!isMerge(id)) return
        var outcome = RouteLooks.Outcome.Unsettled
        try { outcome = lookBackOutcome(id, pagesCame, looking) }
        finally {
            routeLooks.ended(id, look, outcome)
            publish(listOf(id), "route_looked")
        }
    }

    // Whether the look-back settled where the merge sends: not when it could not look (a page missing, no connection, a server below 33), and cut short
    // when the person left before it ended (the app went behind, another conversation opened), to look again when they are back (RouteLooks.resume).
    private suspend fun lookBackOutcome(id: String, pagesCame: Boolean, looking: () -> Boolean): RouteLooks.Outcome {
        val on = session.openNow()
        if (!pagesCame || on == null || on.version < com.wrenchware.messages.protocol.HELD_HISTORY) {
            log("live route look-back not asked pages=${if (pagesCame) 1 else 0} connected=${if (on != null) 1 else 0}")
            return RouteLooks.Outcome.Unsettled
        }
        fun settled(): Boolean {
            if (!looking()) return true
            val merge = shared().merges.firstOrNull { it.id == id } ?: return true
            val (route, loaded) = routeAndLoaded(merge, textRoutesOf(merge))
            return route?.looksBack(loaded, threadCopy.readBackTo(membersOf(id), { callPreview(it) != null }, { summaries[it]?.preview })) != true
        }
        val found = threadCopy.lookBack(id, { membersOf(id) }, { callPreview(it) != null }, { summaries[it]?.preview },
            read = { member, oldest ->
                val answer = session.askOnce(on, Methods.HistoryOlder,
                    paramsOf(HistoryOlderParams(member, oldest.timestamp, oldest.sortKey, oldest.id, heldOnly = true)), looking)
                    ?: throw com.wrenchware.messages.protocol.ConnectionLost("Not asked: the connection or the visit changed.")
                WireJson.decodeFromJsonElement(HistoryOlderResult.serializer(), answer)
            },
            settled = ::settled, drew = { publish(listOf(id), "route_back") })
        // Left before it ended: nothing was settled, whatever the look stopped on (its settled() gives way, and its reads stop, as the person leaves).
        if (!looking()) return RouteLooks.Outcome.Interrupted.also { log("live route look-back interrupted") }
        if (!found) log("live route look-back unsettled")
        return if (found) RouteLooks.Outcome.Settled else RouteLooks.Outcome.Unsettled
    }
    // Each of [routes] with the list's newest preview of it.
    private fun listedOf(routes: List<ChatSummary>) = routes.map { route -> summaries[route.id]?.preview?.let { route.copy(preview = it) } ?: route }
    // The messages read for each of [listed], or for a member not opened yet its preview standing in.
    private fun loadedOf(listed: List<ChatSummary>) = listed.flatMap { threadCopy.messagesOf(it.id) ?: listOfNotNull(it.preview) }
    // The members of [merge] a text can go through: no call record, nothing read-only.
    private fun textRoutesOf(merge: MergeRow) = MergeEdits.displayMembers(merge, summaries).filter { !MergeEdits.isCall(it) && !it.isReadOnly }

    // The member a merge's draft is filed under when its composer gives none: its route as the list knows it, and with no member that takes one, the
    // merge's first.
    private fun filingRoute(mergeId: String): String? = shared().merges.firstOrNull { it.id == mergeId }?.let { m ->
        routeOf(m, textRoutesOf(m))?.chatId ?: m.members.firstOrNull()?.id
    }

    // [server]: what the thread copy draws of [chats] (ThreadCopy.draw), whose copies the sends have taken in already ([matched], Sends.take): building the
    // rows changes nothing of the sends.
    private fun mergedMessages(ids: List<String>, chats: List<ChatSummary>, view: SharedView, server: List<ChatMessage>, matched: OutboxMatches): List<Message> {
        val byId = chats.associateBy { it.id }
        val readers = readFacesOf(server, byId)
        // The photos of an album still waiting for its others, which its collage stands for.
        // After the last lookup (120 s), show what did arrive. Only the missing tiles stay Not confirmed yet; hiding the confirmed photos forever
        // would leave their actions unavailable and make a partial album look as though none of it had reached the service.
        val behind = matched.behind
        // A merge shows only as far back as every member is read (readBackTo); the older rows come as paging reaches them.
        val edge = threadCopy.readBackTo(ids, { callPreview(it) != null }, { summaries[it]?.preview })
        val shown = server.filter { it.id !in behind && it.pendingId !in behind && (edge == null || !it.timestamp.isBefore(edge)) }.sortedWith(order).flatMap { message ->
            val shownId = aliases[message.id] ?: message.pendingId?.let { aliases[it] } ?: message.id
            if (shownId != message.id) shownAs[shownId] = message.id
            val shaped = pixels.dressed(message)
            val one = messageOf(shaped, byId[message.chatId], displayId = shownId)
                ?.let { shown -> if (shown.outgoing && !message.isDeleted) shown.copy(status = steady(shownId, shown.status)) else shown }
                ?.let { shown -> readers[message.id]?.let { shown.copy(readBy = it) } ?: shown }
                ?.let { shown -> reactionsOf(message)?.let { shown.copy(reactions = it) } ?: shown }
                ?.let { shown -> shown.copy(replyTo = shown.replyTo?.let { aliases[it] ?: it }) }
                ?: return@flatMap emptyList()
            // An album's photos each drawn as a tile of one collage; anything asked of a tile (a reaction, a reply) goes to the album's message.
            albumOf(shaped, one).also { parts -> parts.drop(1).forEach { shownAs[it.id] = message.id } }
        }
        val waiting = pending.filter { it.chatId in ids }.flatMap { send ->
            val chat = byId[send.chatId] ?: return@flatMap emptyList()
            val message = ChatMessage(send.localId, send.chatId, chat.accountId, null, send.at, "", send.text.ifEmpty { null }, "text", isOutgoing = true, replyToId = send.replyTo,
                transport = chat.expectedTransport,
                // A file on its way, drawn from the phone's bytes under its own key; an album's photos each under theirs.
                attachments = send.album?.map { (key, f) -> outgoingOf(f, key) } ?: send.file?.let { f -> listOf(outgoingOf(f, send.localId)) }.orEmpty())
            val one = messageOf(message, chat, status = steady(send.localId, send.status))?.let {
                it.copy(route = send.route ?: it.route, replyTo = send.replyTo?.let { real -> aliases[real] ?: real }, notSent = lifecycle.notSentOf(send))
            } ?: return@flatMap emptyList()
            val parts = albumOf(message, one)
            if (send.status != Status.Unconfirmed || send.receiptIds == null) parts
            else {
                val copies = albumCopies(send.chatId, send.receiptIds!!, server, emptySet())
                albumWaiting(parts, copies, unconfirmed = true)
            }
        }
        // Never two rows under one id, whatever a service hands back: the thread's list takes each id once, and a second one ends the app (an album's
        // copies drawn beside the collage that stands for them, for one). The first is kept: the server's own copy before a send's.
        val used = HashSet<String>()
        return (shown + waiting + keptMessages(ids, byId, view)).filter { message ->
            used.add(message.id).also { if (!it) log("live row repeated dropped kind=${if (message.id.startsWith("local:")) "send" else "server"}") }
        }
    }

    // The furthest a sent message has been shown to get (Sending, Sent, Delivered, Read), by the id it is shown under. The same message comes from four
    // places (its event, the lookups, a page read again at every connection, the list's preview), and a staler copy must never take its words back a step.
    // Not sent and the uncertain words come only before it went, and are shown as they come.
    private val furthest = object : LinkedHashMap<String, Status>(64, 0.75f, true) {
        override fun removeEldestEntry(eldest: MutableMap.MutableEntry<String, Status>?) = size > 4000
    }

    private fun steady(id: String, status: Status?): Status? {
        fun rank(of: Status?) = when (of) { Status.Sending -> 0; Status.Sent -> 1; Status.Delivered -> 2; Status.Read -> 3; else -> -1 }
        val was = furthest[id]
        if (status == Status.Failed || status == Status.Unknown || status == Status.Unconfirmed) return status
        // Held from Sent on: a copy that says nothing after Sending… shows nothing rather than Sending… for good.
        if (was != null && rank(was) >= 1 && rank(was) > rank(status)) return was
        if (status != null) furthest[id] = status
        return status
    }

    // An unknown colour reads as red, as on the PC (LabelColors).
    private fun colourOf(word: String) = LabelColour.entries.firstOrNull { it.name.equals(word, ignoreCase = true) } ?: LabelColour.Red

    companion object {
        /** Between one old call record's read and the next (markCallRecordsRead): a few hundred go over a minute or so, not in a burst at Voice. */
        const val CALL_READ_PACE_MS = 200L
        /** A send that went with no receipt and whose copy has not been seen by then says Not confirmed yet (the PC's last lookup, at 120 s). */
        const val UNCONFIRMED_AFTER_MS = 120_000L
        /** How recent a message must be to count as arriving now, for bringing an archived merge back: older ones are a catch-up being read. */
        val ARRIVAL_WINDOW: Duration = Duration.ofMinutes(2)
        /** How often the copies held are compared with the server's, and how many at most ([checkCopies]). */
        const val CHECK_EVERY_MS = 30 * 60_000L
        const val CHECK_COPIES = 64
        /** The pause between the list's conversations read ahead of opening ([keepAhead]). */
        const val KEEP_AHEAD_PACE_MS = 150L
        const val NOT_READY = "Message Link is still reading your server. Try again in a moment."
        const val CANNOT_MERGE = "These conversations can't be merged."
        const val COULD_NOT_DELETE = "Couldn't delete this message. Try again when Message Link Server is connected."
        const val COULD_NOT_REACT = "The service didn't take this reaction."
        /** How long a reaction is drawn before the service's copy shows it; past this, that copy is believed. */
        const val REACTING_MS = 30_000L
        const val DELETE_UNKNOWN = "Message Link Server didn't say whether the message was deleted. Look in the conversation."
        const val COULD_NOT_DELETE_CHAT = "Couldn't delete this conversation. Try again when Message Link Server is connected."
        const val DELETE_CHAT_UNKNOWN = "Message Link Server didn't say whether the conversation was deleted. Look again in a moment before trying again."
        const val COULD_NOT_CHANGE_SPAM = "Couldn't change whether this conversation is spam. Try again when Message Link Server is connected."
        const val SPAM_UNKNOWN = "Message Link Server didn't say whether the spam change worked. Look again in a moment."
        const val COULD_NOT_ARCHIVE = "Couldn't move this conversation. Try again when Message Link Server is connected."
        const val ARCHIVE_UNKNOWN = "Message Link Server didn't say whether the conversation moved. Look again in a moment."
        // Why a send is Not sent, drawn after those words on its row (where Retry is), so no "try again" of their own.
        const val COULD_NOT_SEND_FILE = "The service didn't take this file."
        const val COULD_NOT_SEND = "The service didn't take this message."
        const val NO_CONNECTION = "There was no connection for 10 minutes."
        const val COULD_NOT_KEEP = "Not sent: this phone couldn't save it to send later. Your words are back in its draft."
        const val COULD_NOT_EDIT = "Couldn't change that message. Try again when Message Link Server is connected."
        const val EDIT_UNKNOWN = "That edit may not have gone through. Check the message before editing it again."
        const val COULD_NOT_KEEP_RETRY = "This phone couldn't save the message to send it again, so it wasn't sent."
        const val COULD_NOT_KEEP_TO_SEND = "This phone couldn't save it to send."
        const val NOT_SENT_BEFORE = "A message you were sending didn't go. Your words are back in its draft."
        /** Why a send the app ended on before it left the phone is Not sent, where its draft can't take its words. */
        const val NOT_SENT_CLOSED = "Message Link closed before it was sent."
        const val FILES_NOT_SENT = "A photo or file you were sending didn't go. Send it again from its conversation."
        const val FILES_UNSURE = "A photo or file you were sending may not have gone through. Check its conversation."
        /** How long a send waits for a connection: as long as a scheduled message may run late before it is held instead (ScheduledSendEngine). */
        const val SEND_WAIT_MS = 10 * 60_000L
        /** How long the banner's Dismiss, or a settled refusal's, waits for a connection: past it, the record stays (or is owed) rather than gone later. */
        const val DISMISS_WAIT_S = 30L

        const val KNOWN_OUTGOING = 50
        const val COULD_NOT_SCHEDULE = "Couldn't schedule this message. Try again when Message Link Server is connected."
        const val COULD_NOT_CHANGE_SCHEDULED = "Couldn't change this scheduled message. Try again when Message Link Server is connected."
        const val SCHEDULED_CHANGED = "This scheduled message changed on another device."
        const val SCHEDULED_COULD_NOT_KEEP = "This phone couldn't save the change, so it wasn't made. Try again."
        const val FILE_UNREADABLE = "Couldn't open this file."
        const val SCHEDULED_STILL_ASKING = "Still waiting for Message Link Server to confirm this message. Try again in a moment."
        const val SCHEDULED_GONE = "That message has already gone from Message Link Server: it was sent, or canceled from another device. Check the conversation."
        const val SCHEDULED_GONE_COPY = "That message has already gone from Message Link Server (sent, or canceled from another device), so your words are back as a copy. Check the conversation before scheduling it again."
        const val SCHEDULED_EDIT_COPY = "Message Link Server didn't say whether it took the message back, so your words are back as a copy. Check the conversation before scheduling it again."
        const val SCHEDULED_PARTLY_COPY = "Some of this message may already have been sent, so what you see here is a copy of your words: check the conversation before scheduling it again."
        const val SCHEDULED_ON_ITS_WAY ="This message is already being sent."
        const val SCHEDULED_NO_ANSWER = "Message Link Server didn't answer. Look again in a moment."
        const val SCHEDULED_FILES_UNREAD = "Couldn't edit this message because its files couldn't be read. Try again when Message Link Server is connected."
        const val SCHEDULED_FILES_LOST = "This message's files are no longer on this phone. Edit or cancel it."
        const val SCHEDULED_EDIT_COPY_FILES = "Message Link Server didn't say whether it took the message back, so your words and files are back as a copy. Check the conversation before scheduling them again."
        const val SCHEDULED_FILES_WAIT = "This message's files are no longer on this phone. Edit it once Message Link Server confirms it, or cancel it."
        const val SCHEDULED_FILES_OLD_SERVER = "Message Link Server needs an update to send photos and files later."
        /** Joins a scheduled message's id to a file's place in it: each file is drawn as a message of its own. */
        const val SCHEDULED_PART = "\u001Ffile"
        const val COULD_NOT_START_OVER = "Couldn't start a new conversation. Try again when Message Link Server is connected."
        const val START_OVER_UNKNOWN = "Message Link Server didn't say whether a new conversation started. Look for the New conversation line."
        const val COULD_NOT_ANSWER = "Couldn't send your answer to Hermes. Try again when Message Link Server is connected."
        const val ANSWER_UNKNOWN = "Message Link Server didn't say whether your answer reached Hermes. The request shows how it stands."
        const val REPEAT_NOT_MADE = "Couldn't set up this repeat. Try again when Message Link Server is connected."
        const val REPEAT_CREATE_UNKNOWN = "Message Link Server didn't say whether it set up the repeat. Check the repeats before trying again."
        const val REPEAT_NOT_CANCELLED = "Couldn't cancel this repeat. Try again when Message Link Server is connected."
        const val REPEAT_CANCEL_UNKNOWN = "Message Link Server didn't say whether it canceled the repeat. Check the repeats."
        const val COULD_NOT_START = "Couldn't start this conversation. Try again when Message Link Server is connected."
        const val START_UNKNOWN = "Message Link Server didn't say whether the conversation was opened. Look for it in the list."
        const val FIRST_MESSAGE_UNKNOWN = "Message Link Server didn't say whether your message went. It won't be sent again; look for the conversation in the list."
        const val FIRST_MESSAGE_WENT = "Your message went, but Message Link Server's answer couldn't be read. Look for the conversation in the list."
        const val GROUP_MADE = "The group was made, but Message Link Server's answer couldn't be read. Look for it in the list."
        const val ALREADY_ASKED = "This was already asked for, and Message Link Server didn't say whether it happened. It won't be asked again; look for it in the list."
        const val COULD_NOT_CREATE_GROUP ="Couldn't make this group. Try again when Message Link Server is connected."
        const val GROUP_UNKNOWN = "Message Link Server didn't say whether the group was made. It won't be made again; look for it in the list."
        const val SEARCH_MINIMUM = 3
        const val SEARCH_SPACING_MS = 900L
        const val SEARCH_KEPT_MS = 5 * 60_000L
        const val SEARCH_CACHE = 32
        /** Rows a catch-up reads at once (chats.get): the conversations a replay changed, and those owed a read. */
        const val CHAT_READS = 4
        // How long a replay's changes wait to be drawn together; longer than this, they show as they come (a measured replay of 21 changes took 3 s).
        const val REPLAY_QUIET_MS = 4_000L
        /** One frame at 60 Hz: live events within it are drawn together (publishSoon). */
        const val FRAME_MS = 16L
        /**
         * How long the state said on coming back to the front may take before its connection is taken as dead and opened again: the server answers it
         * at once, so this is the round trip on a slow mobile network with room to spare, and far short of the ping that would notice otherwise.
         */
        const val PROBE_MS = 2_500L
        /** The most client.state reports one call makes (stateClient): the one asked for, and the newest wanted once it is in. */
        const val STATE_REPORTS = 2
        const val MESSENGER_ACCOUNT = "messenger:me"
        /** What a conversation that takes no message says in place of the composer, when its provider gives no words of its own. */
        const val CANNOT_REPLY = "This conversation can't be replied to."
        private val MATCH_WINDOW: Duration = Duration.ofMinutes(2)

        private val order = compareBy<ChatMessage>({ it.timestamp }, { it.sortKey }, { it.id })
        // A row's newest message from a conversation held (rowSource).
        private const val HELD = "held"
    }
}

