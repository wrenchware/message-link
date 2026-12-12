package com.natvlabs.messagelink.sample

import com.natvlabs.messagelink.live.DraftRows
import com.natvlabs.messagelink.live.InboxServer
import com.natvlabs.messagelink.live.LabelEdits
import com.natvlabs.messagelink.live.MergeEdits
import com.natvlabs.messagelink.live.PreferenceRows
import com.natvlabs.messagelink.live.ScheduledRow
import com.natvlabs.messagelink.live.SendPiece
import com.natvlabs.messagelink.live.SendPlan
import com.natvlabs.messagelink.live.WholeHistory
import com.natvlabs.messagelink.model.OutgoingFile
import com.natvlabs.messagelink.protocol.AccountScope
import com.natvlabs.messagelink.protocol.AttachmentBatchParams
import com.natvlabs.messagelink.protocol.AttachmentCaptionSupport
import com.natvlabs.messagelink.protocol.AttachmentFileParams
import com.natvlabs.messagelink.protocol.AttachmentSendParams
import com.natvlabs.messagelink.protocol.CanSendBatchParams
import com.natvlabs.messagelink.protocol.ChatAccount
import com.natvlabs.messagelink.protocol.ChatIdParams
import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatMutationParams
import com.natvlabs.messagelink.protocol.ChatSetParams
import com.natvlabs.messagelink.protocol.ChatSetting
import com.natvlabs.messagelink.protocol.Connection
import com.natvlabs.messagelink.protocol.DeleteParams
import com.natvlabs.messagelink.protocol.EditParams
import com.natvlabs.messagelink.protocol.ErrorCodes
import com.natvlabs.messagelink.protocol.EventKinds
import com.natvlabs.messagelink.protocol.EventsSubscribeParams
import com.natvlabs.messagelink.protocol.EventsSubscribed
import com.natvlabs.messagelink.protocol.HistoryChange
import com.natvlabs.messagelink.protocol.HistoryCopyCheck
import com.natvlabs.messagelink.protocol.HistoryFeedParams
import com.natvlabs.messagelink.protocol.HistoryFeedResult
import com.natvlabs.messagelink.protocol.HistoryOlderParams
import com.natvlabs.messagelink.protocol.HistoryOlderResult
import com.natvlabs.messagelink.protocol.HistoryRowChange
import com.natvlabs.messagelink.protocol.HistorySyncParams
import com.natvlabs.messagelink.protocol.HistorySyncResult
import com.natvlabs.messagelink.protocol.HistoryVerifyParams
import com.natvlabs.messagelink.protocol.HistoryVerifyResult
import com.natvlabs.messagelink.protocol.HostIdentity
import com.natvlabs.messagelink.protocol.HostLimits
import com.natvlabs.messagelink.protocol.HostState
import com.natvlabs.messagelink.protocol.InProcessPeer
import com.natvlabs.messagelink.protocol.MarkReadParams
import com.natvlabs.messagelink.protocol.MediaChunk
import com.natvlabs.messagelink.protocol.MediaReadParams
import com.natvlabs.messagelink.protocol.MessageActionOptions
import com.natvlabs.messagelink.protocol.MessageAttachment
import com.natvlabs.messagelink.protocol.MessageDelivery
import com.natvlabs.messagelink.protocol.MessageIdParams
import com.natvlabs.messagelink.protocol.MessageReaction
import com.natvlabs.messagelink.protocol.Methods
import com.natvlabs.messagelink.protocol.OpState
import com.natvlabs.messagelink.protocol.OpStatus
import com.natvlabs.messagelink.protocol.OpStatusParams
import com.natvlabs.messagelink.protocol.PROTOCOL
import com.natvlabs.messagelink.protocol.ProtocolError
import com.natvlabs.messagelink.protocol.PushOffer
import com.natvlabs.messagelink.protocol.RealtimeEvent
import com.natvlabs.messagelink.protocol.RealtimeKind
import com.natvlabs.messagelink.protocol.ReactParams
import com.natvlabs.messagelink.protocol.ReplyParams
import com.natvlabs.messagelink.protocol.RowJson
import com.natvlabs.messagelink.protocol.ScheduledAnswer
import com.natvlabs.messagelink.protocol.ScheduledCommandParams
import com.natvlabs.messagelink.protocol.ScheduledCreateParams
import com.natvlabs.messagelink.protocol.ScheduledStatus
import com.natvlabs.messagelink.protocol.ScheduledText
import com.natvlabs.messagelink.protocol.ScheduledFile
import com.natvlabs.messagelink.protocol.ScheduledFiles
import com.natvlabs.messagelink.protocol.ScheduledPlacedFile
import com.natvlabs.messagelink.protocol.SendPermission
import com.natvlabs.messagelink.protocol.SendReceipt
import com.natvlabs.messagelink.protocol.SendTextParams
import com.natvlabs.messagelink.protocol.SharedChange
import com.natvlabs.messagelink.protocol.SharedKeys
import com.natvlabs.messagelink.protocol.SharedRow
import com.natvlabs.messagelink.protocol.SharedWriteResult
import com.natvlabs.messagelink.protocol.StateGetParams
import com.natvlabs.messagelink.protocol.StateGetResult
import com.natvlabs.messagelink.protocol.StatePutParams
import com.natvlabs.messagelink.protocol.StatePutResult
import com.natvlabs.messagelink.protocol.StateSyncParams
import com.natvlabs.messagelink.protocol.StateSyncResult
import com.natvlabs.messagelink.protocol.TypingParticipant
import com.natvlabs.messagelink.protocol.TypingState
import com.natvlabs.messagelink.protocol.TypingUpdate
import com.natvlabs.messagelink.protocol.UploadBeginParams
import com.natvlabs.messagelink.protocol.UploadBegun
import com.natvlabs.messagelink.protocol.UploadChunkParams
import com.natvlabs.messagelink.protocol.UploadEnded
import com.natvlabs.messagelink.protocol.UploadIdParams
import com.natvlabs.messagelink.protocol.UploadReceived
import com.natvlabs.messagelink.protocol.UploadRef
import com.natvlabs.messagelink.protocol.WireJson
import kotlinx.coroutines.CoroutineExceptionHandler
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.serialization.KSerializer
import kotlinx.serialization.builtins.ListSerializer
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.put
import java.time.Duration
import java.time.Instant
import java.time.LocalTime
import java.time.ZoneId
import java.util.UUID

/**
 * The demo's server: made-up people (SampleWorld) behind the same protocol a Message Link Server speaks, in this process, so the demo runs the live inbox's
 * own code (its thread copies, older pages, send matching, action options, timed mutes and reminders, labels, merges and drafts) rather than a copy of it.
 * Nothing it does reaches the network or an account: its connections are [Connection.inProcess], its sends go to the made-up people, who receive them,
 * read them and answer, and everything it holds lives in memory until the demo is left.
 *
 * What it keeps is what a server keeps, in its simplest form: one numbered store for every conversation's messages and the list (history.feed, history.sync),
 * the event feed with its replay, the shared rows (state.*), the journal of changes by operation (ops.status), Send later (scheduled.*) and files sent.
 * What a server does with other people and other accounts (New chat, Hermes, pushes) it declines, as a server without them would. Everything it holds is
 * changed on one thread of its own.
 */
@OptIn(ExperimentalCoroutinesApi::class)
class SampleServer(
    parent: CoroutineScope, private val pace: Pace = Pace.HUMAN, private val clock: () -> Instant = Instant::now, private val log: (String) -> Unit = {},
    /** The protocol it answers a connection with: an older one stands in for an older server in the checks. */
    private val protocol: Int = PROTOCOL,
) : InboxServer {
    /** How long the other side takes to receive a message, read it, and answer. */
    data class Pace(val deliveredMs: Long, val readMs: Long, val replyMs: Long) {
        companion object { val HUMAN = Pace(1_200, 3_000, 6_000) }
    }

    private val thread = Dispatchers.Default.limitedParallelism(1)
    private val scope = CoroutineScope(SupervisorJob(parent.coroutineContext[Job]) + thread + CoroutineExceptionHandler { _, e ->
        log("sample server failed type=${e.javaClass.simpleName}")
    })
    private val world = SampleWorld(clock())
    private val epoch = UUID.randomUUID().toString().replace("-", "").take(12)
    private val profile = SharedKeys.profileOf(LOCAL_KEY)!!

    override suspend fun connect(app: String): Connection = Connection.inProcess(app) { deliver, end -> Client(deliver, end) }

    /** Ends what the server still has running (the other side's answers, Send later's timers) and its connections. */
    fun close() {
        scope.launch { clients.toList().forEach { it.end() } }
        scope.coroutineContext[Job]?.cancel()
    }

    // ---- Connections and the event feed ----

    private inner class Client(val deliver: (String) -> Unit, val end: () -> Unit) : InProcessPeer {
        var subscribed = false
        var typing = false
        override fun receive(text: String) { scope.launch { take(this@Client, text) } }
        override fun close() { scope.launch { clients.remove(this@Client) } }
    }

    private val clients = LinkedHashSet<Client>()
    /** The feed's events as sent, for a connection that resumes; the oldest held is [head] - size + 1. */
    private val held = ArrayDeque<String>()
    private var head = 0L

    private fun event(seq: Long, kind: String, payload: JsonElement?) = buildJsonObject {
        put("t", "event"); put("seq", seq); put("epoch", epoch); put("kind", kind); if (payload != null) put("payload", payload)
    }.toString()

    private fun emit(kind: String, payload: JsonElement) {
        val frame = event(++head, kind, payload)
        held.addLast(frame)
        if (held.size > HELD_EVENTS) held.removeFirst()
        for (client in clients) if (client.subscribed) client.deliver(frame)
    }

    private fun realtime(event: RealtimeEvent) = emit(EventKinds.Realtime, encode(RealtimeEvent.serializer(), event))

    private fun take(client: Client, text: String) {
        val frame = runCatching { WireJson.parseToJsonElement(text).jsonObject }.getOrNull() ?: return
        when ((frame["t"] as? JsonPrimitive)?.contentOrNull) {
            "hello" -> {
                clients += client
                client.deliver(buildJsonObject { put("t", "hello"); put("protocol", minOf(protocol, PROTOCOL)); put("app", "sample"); put("server", "Message Link sample") }.toString())
            }
            "req" -> {
                val id = (frame["id"] as? JsonPrimitive)?.contentOrNull ?: return
                val method = (frame["method"] as? JsonPrimitive)?.contentOrNull.orEmpty()
                val params = frame["params"] as? JsonObject
                if (method == Methods.EventsSubscribe) return subscribe(client, id, decode(EventsSubscribeParams.serializer(), params))
                val answer = try {
                    Result.success(journaled(method, params))
                } catch (e: Refusal) {
                    Result.failure(e)
                } catch (e: kotlinx.serialization.SerializationException) {
                    Result.failure(Refusal(ErrorCodes.InvalidRequest, "The request could not be read."))
                }
                client.deliver(buildJsonObject {
                    put("t", "res"); put("id", id)
                    answer.onSuccess { put("result", it) }.onFailure { put("error", encode(ProtocolError.serializer(), (it as Refusal).error)) }
                }.toString())
            }
        }
    }

    // Resumed where the connection asks when the feed still holds it, otherwise started over: a resync, then the state, as a server's event log does.
    private fun subscribe(client: Client, id: String, params: EventsSubscribeParams) {
        val since = params.since
        val resumable = since != null && params.epoch == epoch && since <= head && since >= head - held.size
        client.typing = params.typing
        client.deliver(buildJsonObject {
            put("t", "res"); put("id", id); put("result", encode(EventsSubscribed.serializer(), EventsSubscribed(epoch, head, !resumable)))
        }.toString())
        if (resumable) held.toList().takeLast((head - since!!).toInt()).forEach(client.deliver)
        else {
            client.deliver(event(head, EventKinds.Resync, null))
            client.deliver(event(head, EventKinds.State, encode(HostState.serializer(), state())))
        }
        client.subscribed = true
    }

    private fun state() = HostState(
        identity = HostIdentity(googlePaired = true, localKey = LOCAL_KEY, savedScopes = SCOPES.map { (account, scope) -> AccountScope(account, scope) }),
        limits = HostLimits(firesScheduled = true),
        typing = TypingState(canReceive = true, canSend = true),
    )

    // ---- Calls, and the journal: a change under an operation id is made once, and asked again it is answered as the first time ----

    private class Refusal(code: String, message: String, done: Boolean = false) : Exception(message) {
        val error = ProtocolError(code, message, done = done)
    }

    private val journal = HashMap<String, Result<JsonElement>>()

    private fun journaled(method: String, params: JsonObject?): JsonElement {
        val operation = (params?.get("clientOpId") as? JsonPrimitive)?.contentOrNull ?: return call(method, params)
        journal[operation]?.let { return it.getOrThrow() }
        val result = try { Result.success(call(method, params)) } catch (e: Refusal) { Result.failure(e) }
        journal[operation] = result
        return result.getOrThrow()
    }

    private fun <T> decode(serializer: KSerializer<T>, params: JsonObject?): T = WireJson.decodeFromJsonElement(serializer, params ?: JsonObject(emptyMap()))
    private fun <T> encode(serializer: KSerializer<T>, value: T): JsonElement = WireJson.encodeToJsonElement(serializer, value)
    private val done: JsonElement get() = JsonObject(emptyMap())

    private fun call(method: String, params: JsonObject?): JsonElement = when (method) {
        Methods.AccountsList -> encode(ListSerializer(ChatAccount.serializer()),
            listOf(ChatAccount(SampleWorld.GOOGLE_ACCOUNT, SampleWorld.GOOGLE_NETWORK, "Pixel (sample)", "connected", "google-messages", "google-messages")))
        Methods.ClientState, Methods.TypingSet, Methods.TypingNoteActivity, Methods.MediaUploadAbort, Methods.RefusedDismiss -> {
            if (method == Methods.MediaUploadAbort) uploads.remove(decode(UploadIdParams.serializer(), params).uploadId)
            done
        }
        Methods.PushOffer -> encode(PushOffer.serializer(), PushOffer(available = false))
        Methods.OpsStatus -> encode(OpStatus.serializer(), journal[decode(OpStatusParams.serializer(), params).clientOpId]?.let { result ->
            result.fold({ OpStatus(OpState.Done, it) }, { OpStatus(OpState.Failed, error = (it as Refusal).error) })
        } ?: OpStatus(OpState.Unknown))

        Methods.HistoryFeed -> encode(HistoryFeedResult.serializer(), feed(decode(HistoryFeedParams.serializer(), params)))
        Methods.HistorySync -> encode(HistorySyncResult.serializer(), sync(decode(HistorySyncParams.serializer(), params)))
        Methods.HistoryOlder -> encode(HistoryOlderResult.serializer(), older(decode(HistoryOlderParams.serializer(), params)))
        // The copies are never compared here: each is said to be unknown, and nothing is read again for it.
        Methods.HistoryVerify -> encode(HistoryVerifyResult.serializer(),
            HistoryVerifyResult(decode(HistoryVerifyParams.serializer(), params).chats.map { HistoryCopyCheck(it.chatId, "unknown") }))
        Methods.ChatsGet -> encode(com.natvlabs.messagelink.protocol.ChatSummary.serializer(), world.summary(chat(decode(ChatIdParams.serializer(), params).chatId)))
        Methods.MessagesResolve -> decode(MessageIdParams.serializer(), params).let { p ->
            encode(ChatMessage.serializer(), chat(p.chatId).messages.firstOrNull { it.id == p.messageId || it.pendingId == p.messageId } ?: throw missingMessage())
        }
        Methods.ChatsSendPermission -> encode(SendPermission.serializer(),
            SendPermission(true, "", world.summary(chat(decode(ChatIdParams.serializer(), params).chatId)).capabilities.maxTextLength))
        Methods.ChatsCanMarkRead -> JsonPrimitive(world.chats.containsKey(decode(ChatIdParams.serializer(), params).chatId))
        Methods.ChatsMarkRead -> { markRead(decode(MarkReadParams.serializer(), params)); done }
        Methods.ChatsSet -> encode(com.natvlabs.messagelink.protocol.ChatSummary.serializer(), set(decode(ChatSetParams.serializer(), params)))
        Methods.ChatsDelete -> { deleteChat(decode(ChatMutationParams.serializer(), params).chatId); done }

        Methods.MessagesSend -> decode(SendTextParams.serializer(), params).let { encode(SendReceipt.serializer(), send(chat(it.chatId), it.text, null)) }
        Methods.MessagesReply -> decode(ReplyParams.serializer(), params).let { p ->
            val chat = chat(p.chatId)
            val answered = chat.messages.firstOrNull { it.id == p.messageId } ?: throw missingMessage()
            encode(SendReceipt.serializer(), send(chat, p.text, null, answered.id))
        }
        Methods.MessagesActionOptions -> encode(MessageActionOptions.serializer(), options(decode(MessageIdParams.serializer(), params)))
        Methods.MessagesReact -> { react(decode(ReactParams.serializer(), params)); done }
        Methods.MessagesDelete -> { delete(decode(DeleteParams.serializer(), params)); done }
        Methods.MessagesEdit -> { edit(decode(EditParams.serializer(), params)); done }

        Methods.MediaRead -> encode(MediaChunk.serializer(), media(decode(MediaReadParams.serializer(), params)))
        Methods.MediaUploadBegin -> decode(UploadBeginParams.serializer(), params).let { p ->
            if (p.length > FILE_LIMIT) throw Refusal("unavailable", TOO_LARGE)
            val id = "upload-" + UUID.randomUUID()
            uploads[id] = java.io.ByteArrayOutputStream()
            encode(UploadBegun.serializer(), UploadBegun(id))
        }
        Methods.MediaUploadChunk -> decode(UploadChunkParams.serializer(), params).let { p ->
            val bytes = uploads[p.uploadId] ?: throw Refusal("unavailable", "That upload isn't here.")
            if (p.offset != bytes.size().toLong()) throw Refusal(ErrorCodes.InvalidRequest, "That part of the upload is out of order.")
            bytes.write(java.util.Base64.getDecoder().decode(p.data))
            if (bytes.size() > FILE_LIMIT) { uploads.remove(p.uploadId); throw Refusal("unavailable", TOO_LARGE) }
            encode(UploadReceived.serializer(), UploadReceived(bytes.size().toLong()))
        }
        Methods.MediaUploadEnd -> decode(UploadIdParams.serializer(), params).let { p ->
            val bytes = uploads[p.uploadId] ?: throw Refusal("unavailable", "That upload isn't here.")
            encode(UploadEnded.serializer(), UploadEnded(p.uploadId, bytes.size().toLong()))
        }
        Methods.AttachmentsFilePermission -> encode(SendPermission.serializer(), decode(AttachmentFileParams.serializer(), params).let { p ->
            if (p.file.length > FILE_LIMIT) SendPermission(false, TOO_LARGE) else SendPermission(true, "")
        })
        Methods.AttachmentsCaptionSupport -> encode(AttachmentCaptionSupport.serializer(), AttachmentCaptionSupport(true, 2000))
        Methods.AttachmentsCanSendBatch -> decode(CanSendBatchParams.serializer(), params).let { p ->
            JsonPrimitive(canGroup(p.chatId, p.files.map { it.mimeType }))
        }
        Methods.AttachmentsSend -> decode(AttachmentSendParams.serializer(), params).let { p ->
            val chat = chat(p.chatId)
            encode(SendReceipt.serializer(), send(chat, p.caption?.ifBlank { null }, listOf(keep(p.upload))))
        }
        Methods.AttachmentsSendBatch -> decode(AttachmentBatchParams.serializer(), params).let { p ->
            val chat = chat(p.chatId)
            if (!canGroup(p.chatId, p.uploads.map { it.mimeType })) throw Refusal("unavailable", "Messenger can group two to ten still photos at a time.")
            // One message a photo, named in order by the receipt, as Messenger keeps an album.
            val ids = p.uploads.map { keep(it) }.map { send(chat, null, listOf(it)).pendingMessageId }
            encode(SendReceipt.serializer(), SendReceipt(p.chatId, ids.first(), ids))
        }

        Methods.StateSync -> encode(StateSyncResult.serializer(), stateSync(decode(StateSyncParams.serializer(), params)))
        Methods.StateGet -> encode(StateGetResult.serializer(), StateGetResult(decode(StateGetParams.serializer(), params).keys.mapNotNull { rows[it]?.row() }))
        Methods.StatePut -> encode(StatePutResult.serializer(), put(decode(StatePutParams.serializer(), params)))

        Methods.ScheduledCreate -> encode(ScheduledAnswer.serializer(), schedule(decode(ScheduledCreateParams.serializer(), params)))
        Methods.ScheduledEdit, Methods.ScheduledCancel, Methods.ScheduledSendNow ->
            encode(ScheduledAnswer.serializer(), command(method, decode(ScheduledCommandParams.serializer(), params)))

        SEARCH -> encode(com.natvlabs.messagelink.protocol.Page.serializer(com.natvlabs.messagelink.protocol.SearchHit.serializer()),
            search(decode(com.natvlabs.messagelink.protocol.SearchQueryParams.serializer(), params)))

        // Finding people, groups, Hermes and repeats belong to a server with accounts and an agent: the sample has its own conversations only.
        else -> throw Refusal(ErrorCodes.NotSupported, NOT_IN_SAMPLE)
    }

    // The server's history search, over every message the sample holds (newest first); it keeps no history apart from that ("kept").
    private fun search(params: com.natvlabs.messagelink.protocol.SearchQueryParams): com.natvlabs.messagelink.protocol.Page<com.natvlabs.messagelink.protocol.SearchHit> {
        if (params.source == "kept") throw Refusal(ErrorCodes.NotSupported, NOT_IN_SAMPLE)
        val words = params.request.query.trim()
        val network = params.request.filters?.service
        val hits = world.chats.values.filter { network == null || it.network == network }.flatMap { chat ->
            val summary = world.summary(chat)
            chat.messages.filter { !it.isDeleted && it.text?.contains(words, ignoreCase = true) == true }.map { com.natvlabs.messagelink.protocol.SearchHit(summary, it) }
        }.sortedByDescending { it.message!!.timestamp }.take(PAGE)
        return com.natvlabs.messagelink.protocol.Page(hits)
    }

    private fun chat(id: String) = world.chats[id] ?: throw Refusal("unavailable", "That conversation isn't in the sample.")
    private fun missingMessage() = Refusal("unavailable", "That message isn't in the sample.")

    // ---- The store: every change to a conversation's messages or its row is numbered, one count for all, so the list and each copy read on from theirs ----

    private var store = 0L
    private val messageAt = HashMap<String, Long>()
    private val removedAt = HashMap<String, HashMap<String, Long>>()
    private val chatAt = HashMap<String, Long>()
    /** Every change since the demo began, in order: a conversation's messages ([change]), its row only, or its leaving the list. */
    private class Entry(val at: Long, val chatId: String, val change: HistoryChange?)
    private val entries = ArrayList<Entry>()

    private fun revision(at: Long) = "$epoch.$at"
    private fun positionOf(revision: String?): Long? = revision?.takeIf { it.startsWith("$epoch.") }?.substringAfterLast('.')?.toLongOrNull()?.takeIf { it <= store }

    /** [chat]'s messages changed: numbered, then told as a server tells it (the realtime event, the history change and the row). */
    private fun changed(chat: SampleWorld.Chat, messages: List<ChatMessage>, removed: List<String> = emptyList(), new: Boolean = false, receiptOnly: Boolean = false) {
        val from = revision(chatAt[chat.id] ?: 0)
        val at = ++store
        messages.forEach { messageAt[chat.id + "\n" + it.id] = at }
        removed.forEach { removedAt.getOrPut(chat.id) { HashMap() }[it] = at }
        chatAt[chat.id] = at
        val change = HistoryChange(chat.id, from, revision(at), messages, removed)
        entries += Entry(at, chat.id, change)
        realtime(if (messages.isEmpty()) RealtimeEvent(RealtimeKind.MessageDeleted, chat.id, removed)
            else RealtimeEvent(RealtimeKind.MessageChanged, chat.id, messages.map { it.id }, isNewMessage = new, receivedAt = if (new) clock() else null, receiptOnly = receiptOnly))
        emit(EventKinds.History, encode(HistoryChange.serializer(), change))
        row(chat.id)
    }

    /** [chat]'s row changed and nothing in it (read, archived, muted). */
    private fun rowChanged(chat: SampleWorld.Chat) {
        entries += Entry(++store, chat.id, null)
        realtime(RealtimeEvent(RealtimeKind.ChatChanged, chat.id, listOf(chat.id)))
        row(chat.id)
    }

    private fun row(chatId: String) =
        emit(EventKinds.Row, encode(HistoryRowChange.serializer(), HistoryRowChange(chatId, world.chats[chatId]?.let(world::summary))))

    private fun feed(params: HistoryFeedParams): HistoryFeedResult {
        val since = positionOf(params.since) ?: return HistoryFeedResult(revision(store), reset = true, rows = world.chats.values.map(world::summary))
        val after = entries.filter { it.at > since }
        val ids = after.map { it.chatId }.distinct()
        return HistoryFeedResult(revision(store), rows = ids.mapNotNull { world.chats[it]?.let(world::summary) }, removedRows = ids.filter { it !in world.chats },
            changes = after.mapNotNull { it.change })
    }

    private fun sync(params: HistorySyncParams): HistorySyncResult {
        val chat = chat(params.chatId)
        val current = revision(chatAt[chat.id] ?: 0)
        val since = positionOf(params.since)
        if (since != null) {
            val changed = chat.messages.filter { (messageAt[chat.id + "\n" + it.id] ?: 0) > since }
            val present = chat.messages.map { it.id }.toSet()
            val removed = removedAt[chat.id].orEmpty().filter { (id, at) -> at > since && id !in present }.keys.toList()
            return HistorySyncResult(current, messages = changed, removed = removed)
        }
        val newest = chat.messages.takeLast(params.limit ?: PAGE)
        val more = chat.messages.size > newest.size
        return HistorySyncResult(current, reset = true, messages = newest, moreOlder = more, complete = !more)
    }

    private fun older(params: HistoryOlderParams): HistoryOlderResult {
        val chat = chat(params.chatId)
        val edge = ChatMessage(id = params.beforeId, timestamp = params.beforeTimestamp, sortKey = params.beforeSortKey)
        val before = chat.messages.filter { WholeHistory.order.compare(it, edge) < 0 }
        val page = before.takeLast(params.limit ?: PAGE)
        val more = before.size > page.size
        return HistoryOlderResult(page, more, complete = !more)
    }

    // ---- The made-up people's side: what a send, a read or a setting does there ----

    private fun markRead(params: MarkReadParams) {
        val chat = chat(params.chatId)
        // Read privately (not admitted), the service is told nothing: the phone shows it read itself.
        if (!params.admitted) return
        if (chat.unread == 0 && !chat.markedUnread) return
        chat.unread = 0
        chat.markedUnread = false
        rowChanged(chat)
    }

    private fun set(params: ChatSetParams): com.natvlabs.messagelink.protocol.ChatSummary {
        val chat = chat(params.chatId)
        when (params.setting) {
            ChatSetting.Archived -> chat.archived = params.value
            ChatSetting.Pinned -> chat.pinned = params.value
            ChatSetting.Muted -> chat.muted = params.value
            ChatSetting.MarkedUnread -> chat.markedUnread = params.value
            ChatSetting.Spam -> chat.spam = params.value
        }
        rowChanged(chat)
        return world.summary(chat)
    }

    private fun deleteChat(id: String) {
        val chat = chat(id)
        if (chat.network == SampleWorld.INSTAGRAM_NETWORK) throw Refusal(ErrorCodes.NotSupported, "Instagram conversations can't be deleted from Message Link.")
        world.chats.remove(id)
        entries += Entry(++store, id, null)
        realtime(RealtimeEvent(RealtimeKind.ChatDeleted, id, listOf(id)))
        row(id)
    }

    // A message at the end of [chat], now, and after the last one: two in one instant still sort in the order made.
    private fun add(chat: SampleWorld.Chat, make: (String, Instant) -> ChatMessage): ChatMessage {
        var at = clock()
        chat.messages.lastOrNull()?.timestamp?.let { last -> if (!at.isAfter(last)) at = last.plusMillis(1) }
        val message = make(world.newId(chat), at)
        chat.messages += message
        if (message.isOutgoing) chat.unread = 0 else chat.unread++
        return message
    }

    private var sends = 0

    private fun send(chat: SampleWorld.Chat, text: String?, attachments: List<MessageAttachment>? = null, replyTo: String? = null): SendReceipt {
        val message = add(chat) { id, at ->
            world.message(chat, null, at, text, attachments.orEmpty(), replyTo, id, MessageDelivery("SUCCESS"))
        }
        changed(chat, listOf(message))
        val count = ++sends
        scope.launch { otherSide(chat.id, message.id, count) }
        return SendReceipt(chat.id, message.id)
    }

    // Delivered, then read where the route says so (not SMS, not Google Voice), then a one-to-one conversation types and answers.
    private suspend fun otherSide(chatId: String, messageId: String, count: Int) {
        delay(pace.deliveredMs)
        receipt(chatId, messageId) { it.copy(deliveredParticipantCount = 1) }
        val chat = world.chats[chatId] ?: return
        if (chat.transport != "SMS" && !chat.voice) {
            delay(pace.readMs)
            val readers = chat.people.associate { it.id to (true as Boolean?) }
            receipt(chatId, messageId) { it.copy(seen = true, seenAt = clock(), seenBy = readers, readMark = readers.keys.toList()) }
        }
        if (chat.group) return
        types(chat, true)
        delay(pace.replyMs)
        types(chat, false)
        val now = world.chats[chatId] ?: return
        arrive(now, ANSWERS[(count - 1) % ANSWERS.size])
    }

    private fun receipt(chatId: String, messageId: String, change: (MessageDelivery) -> MessageDelivery) {
        val chat = world.chats[chatId] ?: return
        val message = replace(chat, messageId) { it.copy(delivery = change(it.delivery)) } ?: return
        changed(chat, listOf(message), receiptOnly = true)
    }

    private fun arrive(chat: SampleWorld.Chat, text: String) {
        val from = chat.people.first()
        changed(chat, listOf(add(chat) { id, at -> world.message(chat, from, at, text, id = id) }), new = true)
    }

    private fun types(chat: SampleWorld.Chat, on: Boolean) {
        val person = chat.people.firstOrNull() ?: return
        val update = TypingUpdate(chat.id, if (on) listOf(TypingParticipant(person.id, person.displayName, clock().plusSeconds(8))) else emptyList())
        val frame = event(0, EventKinds.Typing, encode(TypingUpdate.serializer(), update))
        for (client in clients) if (client.subscribed && client.typing) client.deliver(frame)
    }

    private fun replace(chat: SampleWorld.Chat, messageId: String, change: (ChatMessage) -> ChatMessage): ChatMessage? {
        val index = chat.messages.indexOfFirst { it.id == messageId }
        if (index < 0) return null
        return change(chat.messages[index]).also { chat.messages[index] = it }
    }

    private fun options(params: MessageIdParams): MessageActionOptions {
        val chat = chat(params.chatId)
        val message = chat.messages.firstOrNull { it.id == params.messageId } ?: throw missingMessage()
        val mine = message.reactions.filter { it.participantId == chat.self }.map { it.key }
        return MessageActionOptions(canReply = !chat.voice, addReactions = if (chat.voice) emptyList() else REACTIONS, removeReactions = mine, anyReaction = !chat.voice,
            canEdit = message.isOutgoing && !message.isDeleted && chat.network == SampleWorld.MESSENGER_NETWORK && message.attachments.isEmpty(),
            canDeleteForMe = true, canDeleteForEveryone = message.isOutgoing && !message.isDeleted)
    }

    private fun react(params: ReactParams) {
        val chat = chat(params.chatId)
        val message = replace(chat, params.messageId) { m ->
            m.copy(reactions = m.reactions.filter { it.participantId != chat.self } + if (params.remove) emptyList() else listOf(MessageReaction(params.reaction, chat.self)))
        } ?: throw missingMessage()
        changed(chat, listOf(message))
    }

    private fun delete(params: DeleteParams) {
        val chat = chat(params.chatId)
        if (params.forEveryone) {
            val message = replace(chat, params.messageId) { it.copy(isDeleted = true, text = null, attachments = emptyList()) } ?: throw missingMessage()
            changed(chat, listOf(message))
        } else {
            if (!chat.messages.removeAll { it.id == params.messageId }) throw missingMessage()
            changed(chat, emptyList(), listOf(params.messageId))
        }
    }

    private fun edit(params: EditParams) {
        val chat = chat(params.chatId)
        val message = replace(chat, params.messageId) { it.copy(text = params.text, editedAt = clock()) } ?: throw missingMessage()
        changed(chat, listOf(message))
    }

    // ---- Files: the bytes sent are kept in memory, so a photo sent here reads back like any other ----

    private val uploads = HashMap<String, java.io.ByteArrayOutputStream>()
    private val files = HashMap<String, ByteArray>()

    private fun keep(upload: UploadRef): MessageAttachment = sent(upload.fileName, upload.mimeType, claim(upload), upload.isVoiceNote, upload.durationSeconds)

    // A finished upload's bytes, taken from the uploads: a send or a Send later names each once.
    private fun claim(upload: UploadRef): ByteArray {
        val bytes = uploads.remove(upload.uploadId)?.toByteArray() ?: throw Refusal("unavailable", "That upload isn't here.")
        if (bytes.size.toLong() != upload.length) throw Refusal(ErrorCodes.InvalidRequest, "The upload isn't whole.")
        return bytes
    }

    // Bytes kept as a sent file, read back like any other.
    private fun sent(name: String, mimeType: String, bytes: ByteArray, isVoiceNote: Boolean, durationSeconds: Double?): MessageAttachment {
        val key = SENT + UUID.randomUUID().toString().replace("-", "")
        files[key] = bytes
        val type = when {
            mimeType.startsWith("image/") -> "img"
            mimeType.startsWith("video/") -> "video"
            isVoiceNote || mimeType.startsWith("audio/") -> "audio"
            else -> "file"
        }
        return MessageAttachment(name, type, mimeType, bytes.size.toLong(), isVoiceNote, id = key, durationSeconds = durationSeconds)
    }

    // Messenger puts two to ten still photos in one album; the other services send one at a time.
    private fun canGroup(chatId: String, types: List<String>) = world.chats[chatId]?.network == SampleWorld.MESSENGER_NETWORK && types.size in 2..10 &&
        types.all { it.startsWith("image/", ignoreCase = true) && !it.equals("image/gif", ignoreCase = true) }

    private fun media(params: MediaReadParams): MediaChunk {
        val attachment = params.attachment
        val bytes = attachment.id?.let { files[it] ?: scheduledFile(it) } ?: SampleMedia.bytesOf(attachment.id, attachment.sourceUrl, params.inline)
            ?: throw Refusal("unavailable", "That picture isn't in the sample.")
        val from = params.offset.coerceIn(0, bytes.size.toLong()).toInt()
        val to = minOf(bytes.size, from + params.count.coerceAtLeast(0))
        return MediaChunk(java.util.Base64.getEncoder().encodeToString(bytes.copyOfRange(from, to)), bytes.size.toLong())
    }

    // ---- The shared rows (state.*): one numbered commit for each write, told on the feed ----

    private class Row(val key: String, val rev: Long, val value: JsonElement?) {
        fun row() = SharedRow(key, rev, value, deleted = value == null)
    }

    private val rows = HashMap<String, Row>()
    private var sharedRev = 0L

    private fun commit(writes: List<Pair<String, JsonElement?>>): Long {
        val rev = ++sharedRev
        val written = writes.map { (key, value) -> Row(key, rev, value).also { rows[key] = it }.row() }
        emit(EventKinds.Shared, encode(SharedChange.serializer(), SharedChange(epoch, rev, written)))
        return rev
    }

    private fun stateSync(params: StateSyncParams): StateSyncResult {
        val since = params.since?.takeIf { it.epoch == epoch && it.rev <= sharedRev }
            ?: return StateSyncResult(epoch, sharedRev, reset = true, rows = rows.values.filter { it.value != null }.map { it.row() })
        return StateSyncResult(epoch, sharedRev, rows = rows.values.filter { it.rev > since.rev }.sortedBy { it.rev }.map { it.row() })
    }

    // Each write on its own condition: none, created only (0), or only while the row is at the rev named, in this space.
    private fun put(params: StatePutParams): StatePutResult {
        val taken = ArrayList<Pair<String, JsonElement?>>()
        val conflicts = HashMap<String, SharedWriteResult>()
        for (write in params.writes) {
            val row = rows[write.key]
            val ok = when (val rev = write.ifRev) {
                null -> true
                0L -> row?.value == null
                else -> (params.epoch == null || params.epoch == epoch) && row?.rev == rev
            }
            if (ok) taken += write.key to write.value?.takeIf { it !is JsonNull }
            else conflicts[write.key] = SharedWriteResult(write.key, "conflict", row?.rev ?: 0, row?.row())
        }
        val rev = if (taken.isEmpty()) sharedRev else commit(taken)
        return StatePutResult(rev, params.writes.map { conflicts[it.key] ?: SharedWriteResult(it.key, "written", rev) })
    }

    private fun shared(category: String, id: String) = SharedKeys.keyOf(profile, category, id)

    // ---- Send later: a row the server writes and fires itself ----

    private val retired = HashSet<String>()
    private val timers = HashMap<String, Job>()

    private fun scheduledRow(id: String) = rows[SharedKeys.Scheduled.keyOf(profile, id)]?.takeIf { it.value != null }
    private fun scheduledOf(row: Row) = RowJson.decodeFromJsonElement(ScheduledRow.serializer(), row.value!!)

    private fun writeScheduled(row: ScheduledRow): Long {
        val rev = commit(listOf(SharedKeys.Scheduled.keyOf(profile, row.id) to RowJson.encodeToJsonElement(ScheduledRow.serializer(), row)))
        timers.remove(row.id)?.cancel()
        if (row.state == "waiting") timers[row.id] = scope.launch {
            delay(Duration.between(clock(), row.due).toMillis().coerceAtLeast(0))
            timers.remove(row.id)
            fire(row.id)
        }
        return rev
    }

    // Each message's photos and files (protocol 37), by its id, in the order the row names them, until it leaves the schedule.
    private val scheduledFiles = HashMap<String, List<ByteArray>>()

    private fun schedule(params: ScheduledCreateParams): ScheduledAnswer {
        val id = ScheduledStatus.idOf(params.clientOpId)
        if (id in retired) return ScheduledAnswer(ScheduledStatus.Retired, id)
        chat(params.chatId)
        val asked = params.files.orEmpty()
        if (params.text.isBlank() && asked.isEmpty()) return ScheduledAnswer(ScheduledStatus.Refused, message = "Enter a message to send later.")
        // The server's own limits (AttachmentBatchRules): ten at most, and more than one only as photos. The uploads are let go however it ends.
        val refusal = when {
            asked.size > ScheduledFiles.MAX -> "Attach up to ${ScheduledFiles.MAX} photos at a time."
            asked.size > 1 && asked.any { !it.upload.mimeType.startsWith("image/", ignoreCase = true) } -> "Choose photos for multiple selection. Other files can be sent one at a time."
            asked.any { it.upload.length > FILE_LIMIT } -> TOO_LARGE
            else -> null
        }
        val bytes = try { asked.map { claim(it.upload) } } catch (e: Refusal) { asked.forEach { uploads.remove(it.upload.uploadId) }; throw e }
        if (refusal != null) return ScheduledAnswer(ScheduledStatus.Refused, message = refusal)
        val files = asked.map { ScheduledFile(it.upload.fileName, it.upload.mimeType, it.upload.length, it.upload.isVoiceNote, it.upload.durationSeconds, it.width, it.height) }
        if (bytes.isNotEmpty()) scheduledFiles[id] = bytes
        val rev = writeScheduled(ScheduledRow(id, params.chatId, params.text, params.due, params.replyToId, params.replyPreview, files = files))
        return ScheduledAnswer(ScheduledStatus.Done, id, rev)
    }

    // A scheduled message's file, by ScheduledFiles.idOf, while the message is in the schedule.
    private fun scheduledFile(attachmentId: String): ByteArray? {
        if (!attachmentId.startsWith(ScheduledFiles.PREFIX)) return null
        val rest = attachmentId.removePrefix(ScheduledFiles.PREFIX)
        val place = rest.substringBefore(':').toIntOrNull() ?: return null
        val id = rest.substringAfter(':')
        return scheduledRow(id)?.let { scheduledFiles[id]?.getOrNull(place) }
    }

    private fun command(method: String, params: ScheduledCommandParams): ScheduledAnswer {
        val row = scheduledRow(params.id)
        // As the server answers: an id it never saw is closed for good by a rev-0 discard (done), and only one already gone is retired.
        if (row == null) {
            if (params.ifRev == 0L && retired.add(params.id)) return ScheduledAnswer(ScheduledStatus.Done, params.id)
            return ScheduledAnswer(ScheduledStatus.Retired, params.id)
        }
        if (params.ifRev != 0L && params.ifRev != row.rev) return ScheduledAnswer(ScheduledStatus.Conflict, params.id, row.rev)
        val kept = scheduledOf(row)
        if (kept.state == "sending") return ScheduledAnswer(ScheduledStatus.AlreadySending, params.id, row.rev)
        if (method == Methods.ScheduledSendNow) { fire(params.id); return ScheduledAnswer(ScheduledStatus.Done, params.id) }
        timers.remove(params.id)?.cancel()
        retired += params.id
        val rev = commit(listOf(row.key to null))
        // Nothing of it is kept once it leaves: an edit's client read its files first.
        scheduledFiles.remove(params.id)
        return ScheduledAnswer(ScheduledStatus.Done, params.id, rev,
            text = if (method == Methods.ScheduledEdit) ScheduledText(kept.chatId, kept.textLeft, kept.due, kept.replyToId, kept.replyPreview,
                kept.filesLeft.map { (place, file) -> ScheduledPlacedFile(place, file) }) else null)
    }

    // Sent at its time: on its way, then sent into its conversation and gone from the rows. Its files go first as Send sends them: one file carries the
    // words when it answers nothing, each other file goes on its own (a set of photos as the sample keeps an album: a message each), and the words follow.
    private fun fire(id: String) {
        val row = scheduledRow(id) ?: return
        val kept = scheduledOf(row)
        writeScheduled(kept.copy(state = "sending"))
        world.chats[kept.chatId]?.let { chat ->
            val replyTo = kept.replyToId?.takeIf { reply -> chat.messages.any { it.id == reply } }
            val bytes = scheduledFiles[id].orEmpty()
            val held = kept.filesLeft.mapNotNull { (place, file) -> bytes.getOrNull(place)?.let { file to it } }
            val files = held.map { (file, data) -> sent(file.name, file.mimeType, data, file.isVoiceNote, file.durationSeconds) }
            val words = kept.textLeft.ifBlank { null }
            // The phone's own plan (SendPlan), as the real server's Send later follows the window's: the sample takes captions, and keeps no albums. A
            // message that answers another carries no caption, as the server's does not.
            val plan = SendPlan.make(held.map { (file, data) -> OutgoingFile(file.name, file.mimeType, data, voiceSeconds = if (file.isVoiceNote) file.durationSeconds ?: 0.0 else null) },
                words, AttachmentCaptionSupport(true, null).takeIf { replyTo == null }, album = false)
            plan.pieces.forEach { piece ->
                when (piece) {
                    is SendPiece.Album -> piece.items.forEach { send(chat, null, listOf(files[it])) }
                    is SendPiece.One -> send(chat, words.takeIf { piece.captioned }, listOf(files[piece.item]))
                    SendPiece.Words -> send(chat, words, null, replyTo)
                }
            }
        }
        retired += id
        scheduledFiles.remove(id)
        commit(listOf(row.key to null))
    }

    // ---- What the shared rows hold when the demo begins: the merges, the labels, a draft, a reminder, a message to send later, the private reading ----

    init {
        val now = clock()
        val summaries = world.chats.mapValues { world.summary(it.value) }
        var merges: JsonElement? = null
        val shown = HashMap<String, String>()
        SampleWorld.MERGES.forEachIndexed { i, (title, members) ->
            val id = "merged:" + (i + 1).toString().padStart(32, '0')
            merges = MergeEdits.create(merges, id, title, members.map { MergeEdits.snapshot(summaries.getValue(it)) })
            members.forEach { shown[it] = id }
            // Becca's merge is pinned.
            if (i == 0) merges = MergeEdits.set(merges, id, mapOf("Pinned" to JsonPrimitive(true)), now)
        }
        var labels: JsonElement? = null
        SampleWorld.LABELS.forEachIndexed { i, (name, colour, chats) ->
            val id = "label-${i + 1}"
            labels = LabelEdits.create(labels, id, name, colour, null)
            chats.map { shown[it] ?: it }.distinct().forEach { labels = LabelEdits.set(labels, it, id, true) }
        }
        val (draftChat, draftText) = SampleWorld.DRAFT
        val tomorrow = java.time.LocalDate.now().plusDays(1).atTime(8, 0).atZone(ZoneId.systemDefault()).toInstant()
        commit(listOf(
            SharedKeys.Merges.keyOf(profile) to merges,
            SharedKeys.Labels.keyOf(profile) to labels,
            DraftRows.key(profile, draftChat, MESSENGER_SCOPE)!! to DraftRows.value(draftText),
            SharedKeys.Snooze.keyOf(profile, SampleWorld.SNOOZED) to PreferenceRows.snooze(profile, SampleWorld.SNOOZED, tomorrow),
        ) + READ_OPENLY.map { shared(SharedKeys.Preferences, SharedKeys.PrivateReadingRowPrefix + it) to JsonPrimitive(false) })
        // Tommy's birthday message, at eight tonight, or tomorrow once eight has passed.
        val (tommy, birthday) = SampleWorld.SCHEDULED
        val eight = java.time.LocalDate.now().atTime(LocalTime.of(20, 0)).atZone(ZoneId.systemDefault()).toInstant().let { if (it.isAfter(now)) it else it.plus(Duration.ofDays(1)) }
        writeScheduled(ScheduledRow(ScheduledStatus.idOf("sample-seed-tommy"), tommy, birthday, eight))
    }

    companion object {
        /** The key the shared rows are filed under, as a server's identity gives one: made up, and the same every run. */
        const val LOCAL_KEY = "sample:local-key"
        const val MESSENGER_SCOPE = "messenger:sample-scope"
        /** Each account's one-way scope, which drafts and saved messages are filed under. */
        val SCOPES = mapOf(
            SampleWorld.GOOGLE_ACCOUNT to "google:sample-scope", SampleWorld.MESSENGER_ACCOUNT to MESSENGER_SCOPE,
            SampleWorld.INSTAGRAM_ACCOUNT to "instagram:sample-scope", SampleWorld.VOICE_ACCOUNT to "gvoice:sample-scope",
        )
        /** Instagram has no row on purpose: a service with no choice saved is read privately, and the demo shows that. */
        private val READ_OPENLY = listOf("google-messages", "messenger", "google-voice")
        private val REACTIONS = listOf("❤️", "😂", "😮", "😢", "👍", "👎")
        private val ANSWERS = listOf("Sounds good!", "Ha, yes 😄", "On my way", "Perfect, thanks", "Let me check and get back to you", "👍", "Love that", "Talk soon")
        private const val PAGE = 50
        private const val HELD_EVENTS = 4096
        private const val FILE_LIMIT = 16L * 1024 * 1024
        private const val TOO_LARGE = "The sample takes files up to 16 MB."
        private const val SENT = "sample-sent:"
        private const val SEARCH = "search.query"
        const val NOT_IN_SAMPLE = "The sample has only its own conversations."
    }
}
