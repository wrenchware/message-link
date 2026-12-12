package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.live.LiveInbox.Companion.COULD_NOT_KEEP
import com.natvlabs.messagelink.live.LiveInbox.Companion.COULD_NOT_KEEP_RETRY
import com.natvlabs.messagelink.live.LiveInbox.Companion.COULD_NOT_KEEP_TO_SEND
import com.natvlabs.messagelink.live.LiveInbox.Companion.COULD_NOT_SEND
import com.natvlabs.messagelink.live.LiveInbox.Companion.COULD_NOT_SEND_FILE
import com.natvlabs.messagelink.live.LiveInbox.Companion.DISMISS_WAIT_S
import com.natvlabs.messagelink.live.LiveInbox.Companion.FILES_NOT_SENT
import com.natvlabs.messagelink.live.LiveInbox.Companion.FILES_UNSURE
import com.natvlabs.messagelink.live.LiveInbox.Companion.FILE_UNREADABLE
import com.natvlabs.messagelink.live.LiveInbox.Companion.NOT_READY
import com.natvlabs.messagelink.live.LiveInbox.Companion.NOT_SENT_BEFORE
import com.natvlabs.messagelink.live.LiveInbox.Companion.NOT_SENT_CLOSED
import com.natvlabs.messagelink.live.LiveInbox.Companion.NO_CONNECTION
import com.natvlabs.messagelink.live.LiveInbox.Companion.SEND_WAIT_MS
import com.natvlabs.messagelink.live.LiveInbox.Companion.UNCONFIRMED_AFTER_MS
import com.natvlabs.messagelink.model.DraftReply
import com.natvlabs.messagelink.model.NotSent
import com.natvlabs.messagelink.model.OutgoingFile
import com.natvlabs.messagelink.model.SendNote
import com.natvlabs.messagelink.model.Status
import com.natvlabs.messagelink.protocol.NoConnectionInTime
import com.natvlabs.messagelink.protocol.OpStatus
import com.natvlabs.messagelink.protocol.OutcomeUnknown
import com.natvlabs.messagelink.protocol.ProtocolSession
import com.natvlabs.messagelink.protocol.SendReceipt
import com.natvlabs.messagelink.protocol.ServerRefused
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import java.time.Instant

/** The server's side of a send (the inbox's session; an in-memory server in the checks). */
internal interface SendPort {
    /** Asks the server for [send]'s words (messages.send, or messages.reply), once under its operation; [leaving] runs just before it can leave. */
    suspend fun sendText(send: PendingSend, leaving: suspend () -> Unit): SendReceipt
    /** What the server's journal says became of [operationId] (ops.status). */
    suspend fun status(operationId: String): OpStatus
    /** Takes away the server's record of a refused send (outbox.dismiss), under the operation [ask]. */
    suspend fun dismiss(ask: String, operationId: String, by: Instant)
}

/** What the inbox does for a send: draw it, say a word, and look its copy up. */
internal interface SendHost {
    fun publish(ids: List<String>, why: String)
    fun publishAll(why: String)
    fun notice(words: String)
    /** The outgoing rows [chatId] holds now, none of which a send pressed now can be the copy of. */
    fun outgoingHeld(chatId: String): Set<String>
    /** [id] (a receipt, or an album's photo) shown under [local], the send's row. */
    fun alias(id: String, local: String)
    /** The id the thread shows a message of the server's under. */
    fun shownId(real: String): String
    /** The phone's own bytes for [send]'s pictures go. */
    fun forgetPictures(send: PendingSend)
    /** [send]'s pictures drawn from the phone's own bytes, its row's and its album's, until [forgetPictures]. */
    fun holdPictures(send: PendingSend)
    /** [send]'s file drawn and opened from [source], which reads it from the phone's shelf each time it is needed, until [forgetPictures]. */
    fun shelve(send: PendingSend, source: ShelvedFile)
    /** The server's copies of [ids] in [chatId] looked up and taken in; false when there was nothing new to take in. */
    suspend fun lookUp(chatId: String, ids: List<String>): Boolean
    /** [send]'s copy has come ([match]): the phone's pixels and shapes carried over to it, so it draws at once. */
    fun matched(send: PendingSend, match: OutboxMatch)
}

/** When a send was meant to go: now, or at a time set with Send later. Retry sends at once, so a Send later's Not sent row never offers it. */
internal enum class SendKind { Now, Later }

internal class PendingSend(
    val localId: String, val chatId: String, val text: String, val replyTo: String?, val at: Instant, val operationId: String,
    var status: Status = Status.Sending, var receiptId: String? = null,
    /** A file being sent, drawn from the phone's own bytes (OwnPixels) until the server's copy arrives. */
    val file: OutgoingFile? = null,
    /** Photos sent as one message (a Messenger album), in order, each drawn from the phone's bytes under its own key; the first's is [localId]. */
    val album: List<Pair<String, OutgoingFile>>? = null,
    /** The service's own message for each of [album]'s photos, in order, where it keeps an album as one message per photo (Messenger). */
    var receiptIds: List<String>? = null,
    val route: com.natvlabs.messagelink.model.Route? = null,
    /** What the list shows it under, where its words go back to if it certainly did not go. */
    val listId: String = chatId,
    /** Outgoing rows its conversation already held when Send was pressed: never its own copy, whatever they say. */
    val known: Set<String> = emptySet(),
    /** Asked of the server: only from here on can a row be taken for its copy by its words alone. */
    var asked: Boolean = false,
    /** The server has answered for it, or its copy has come: nothing of it is left to keep on the phone. */
    var answered: Boolean = false,
    /** Part of files sent together, kept on the phone as that [FileBatch] rather than on its own, until words are taken apart from it ([Sends.apart]). */
    var batch: FileBatch? = null,
    /** It may have left the phone: written down before it is asked, or from the start where a connection was open when Send was pressed. */
    var left: Boolean = false,
    /** Past this it no longer waits for a connection, and is not sent rather than sent late. */
    var deadline: Instant = at,
    val kind: SendKind = SendKind.Now,
) {
    /** Why it certainly did not go, after Not sent on its row; null where there is nothing to say beyond Not sent, and for any other state. */
    var reason: String? = null
    /** The server holds a record of the refusal (a refused: row, for every device), which Retry, Edit and Remove take away. */
    var refusedOnServer: Boolean = false
    /** Taken back to edit: its words are on their way to the draft, so the row offers nothing more. */
    var taken: Boolean = false
    /** Certainly not sent, on its Not sent row. */
    val refused get() = status == Status.Failed
    val words get() = file == null && album == null
    /** What the outbox matches of it ([Outbox.match]): plain values, read now. */
    fun outboxSend() = OutboxSend(localId, chatId, text, at, status, receiptId, receiptIds, album?.size, file?.mimeType?.substringBefore('/'), asked, known)
}

/**
 * Files sent together, kept on the phone as one until each has been answered for. [sends] is null until they are queued ([queue]), and what is kept of
 * them follows from those sends, until a refusal or a Retry takes a part or the words away from it.
 */
internal class FileBatch(val listId: String, val chatId: String, var words: String, val at: Instant, val files: Int) {
    var sends: List<PendingSend>? = null
        private set
    val left = ArrayList<String>()
    var parts = 0
    var wordsOperation: String? = null
    var wordsApart = false
        private set
    var known: Set<String> = emptySet()
        private set

    /** Its pieces, each a send whose batch is this one: the files' (an album is one part), and the words' own where no file carries them. */
    fun queue(pieces: List<PendingSend>) {
        val (files, words) = pieces.partition { !it.words }
        sends = pieces
        parts = files.size
        known = pieces.first().known
        wordsApart = words.isNotEmpty()
        wordsOperation = words.firstOrNull()?.operationId ?: files.firstOrNull { it.text.isNotEmpty() }?.operationId
    }
    /** [operationId] no longer answered for here, nor the words if they were its: true when it had been written down as leaving with this batch. */
    fun letGo(operationId: String): Boolean {
        if (wordsOperation == operationId) { words = ""; wordsOperation = null }
        return left.remove(operationId)
    }
    fun kept() = KeptSend(left.toList(), listId, chatId, words, at, files = files, parts = parts, wordsOperation = wordsOperation, wordsApart = wordsApart, known = known.toList())
}

/**
 * Files and words as Send was pressed on them: sent from what the list shows as [listId] to [chatId], each file under the key its row is drawn by, the
 * words (null for none) under [wordsLocal] where they go as their own message.
 */
internal class FilesPressed(
    val listId: String, val chatId: String, val files: List<Pair<String, OutgoingFile>>, val words: String?, val wordsLocal: String, val at: Instant,
    val route: com.natvlabs.messagelink.model.Route?,
)

/** The send could not be written down as leaving, so it was not asked of the server. */
internal class CouldNotKeep : java.io.IOException("The send could not be marked as leaving, so it was not asked.")

/**
 * Each send from Send until it is settled: its state and the moves it can make, written down on the phone before it can leave, the confirmation and
 * journal schedules, what a next start makes of a send the app ended under (whether a batch's words and files went, are unsure, or come back as a draft),
 * Retry, Edit and Remove on a Not sent row, and the dismissals owed to the server. A send whose outcome is uncertain is never sent again: nothing here
 * asks the server for a send but [deliver] and [deliverFiles], and those only for a send just pressed or a Retry the person tapped.
 * The inbox builds a text's send and draws the rows; [files] plans and uploads files; drawing hands the server's copies to [Outbox.match] over [pending].
 */
internal class Sends(
    private val port: SendPort, private val files: OutgoingFiles, private val host: SendHost, private val drafts: DraftReturns, private val store: InboxMemory?, private val scope: CoroutineScope,
    private val log: (String) -> Unit = {}, private val now: () -> Instant = Instant::now, private val sleep: suspend (Long) -> Unit = { delay(it) },
) {
    /** Every send not yet settled, and refused ones kept as their Not sent rows, in the order they were pressed. */
    internal val pending = ArrayList<PendingSend>()
    private val journal = Journal(port::status, sleep)

    /**
     * The server's copies of a conversation about to be drawn ([server]) taken in: which are sends' own (Outbox.match against [aliases], the ids shown
     * under others now), shown under their rows' ids, and the sends whose copy has come settled and let go. The rows are then built from what it returns
     * and [pending], with nothing of the sends changed.
     */
    fun take(server: List<com.natvlabs.messagelink.protocol.ChatMessage>, aliases: Map<String, String>, window: java.time.Duration): OutboxMatches {
        val matched = Outbox.match(pending.map { it.outboxSend() }, server, aliases, window)
        matched.aliases.forEach { (id, local) -> host.alias(id, local) }
        matched.matches.forEach { match -> host.matched(pending.first { it.localId == match.localId }, match) }
        val arrived = pending.filter { it.localId in matched.arrived }
        pending.removeAll(arrived.toSet())
        // The server's copy draws its own picture now; the phone's bytes for it go.
        arrived.forEach(host::forgetPictures)
        // Its own copy has come, ahead of its answer or instead of one: nothing of it is left to keep.
        if (arrived.any { !it.answered }) {
            arrived.forEach { it.answered = true }
            scope.launch { keepSends() }
        }
        return matched
    }

    // The one place a send's status changes, and only along a move a send can make (MOVES); any other is said and refused.
    private fun move(send: PendingSend, to: Status) {
        if (to !in MOVES[send.status].orEmpty()) return log("live send move refused from=${send.status} to=$to")
        send.status = to
    }

    private fun newLocal() = "local:" + java.util.UUID.randomUUID().toString().replace("-", "")

    private val batches = ArrayList<FileBatch>()
    // The last run's file sends still being asked about: nothing of them can be drawn, as their bytes were not kept.
    private val earlierBatches = ArrayList<KeptSend>()
    private val sendsReady = kotlinx.coroutines.CompletableDeferred<Unit>()
    private val sendsWrite = kotlinx.coroutines.sync.Mutex()
    private var sendsKept: List<KeptSend> = emptyList()

    /** How long a send waits for a connection (the wait the PC's and the server's scheduled sends allow), past which it is not sent, rather than sent however late. */
    internal var sendWaitMillis = SEND_WAIT_MS

    private fun stillOpen(send: PendingSend) = !send.answered && send.status != Status.Failed && send in pending

    // Written and waited for before a send's draft goes, so the words are always in one place or the other. False when it could not be: what was kept before stands.
    suspend fun keepSends(): Boolean {
        val store = store ?: return true
        sendsReady.await()
        return sendsWrite.withLock {
            // Words taken apart from a batch are kept as their own, not as one of its open sends.
            batches.removeAll { batch -> batch.sends?.none { it.batch === batch && stillOpen(it) } == true }
            // Refused words are kept too, as their row: Retry is on the row, not in the message box, so the draft doesn't hold them.
            // A Send later's files that will not go are kept as their rows too, each with its bytes.
            val kept = pending.filter { it.batch == null && stillOpen(it) || it.refused && (it.words || laterFile(it)) }
                .map { unreadFiles[it.operationId] ?: keptOf(it) } + batches.map { it.kept() } + earlierBatches
            if (kept == sendsKept) return@withLock true
            val wrote = withContext(Dispatchers.IO) {
                runCatching { store.writeSends(kept) }.onFailure { log("live sends keep failed type=${it.javaClass.simpleName}") }.isSuccess
                    // Bytes no kept row names any more go, once the record no longer names them.
                    .also { if (it) runCatching { store.keepNotSentFiles(kept.filter { k -> k.notSentFile }.flatMapTo(HashSet()) { k -> k.operationIds }) } }
            }
            if (wrote) sendsKept = kept
            wrote
        }
    }

    // About to be asked of the server: written down first, so a next start knows it may have left. An app ended between the two errs on the side of "may have".
    suspend fun leaving(send: PendingSend) {
        namedHere += send.operationId
        val batch = send.batch
        if (batch != null) {
            if (send.operationId !in batch.left) {
                batch.left += send.operationId
                if (!keepSends()) { batch.left -= send.operationId; throw CouldNotKeep() }
            }
        } else if (!send.left) {
            send.left = true
            if (!keepSends()) { send.left = false; throw CouldNotKeep() }
        }
        send.asked = true
    }

    // Sends the app ended before the server answered for. One that never left is certainly not sent: its words go back to the draft. One that may have left is asked of
    // the server's journal, and without an answer that settles it stays "May not have sent" with its words to copy, until the person dismisses it. Never sent again.
    suspend fun recallSends() {
        val kept = store?.let { store -> withContext(Dispatchers.IO) { runCatching { store.readSends() }.getOrDefault(emptyList()) } }.orEmpty()
        val texts = ArrayList<PendingSend>()
        for (k in kept) {
            if (k.files > 0) { earlierBatches += k; continue }
            val operation = k.operationIds.firstOrNull() ?: continue
            // A Send later's file that will not go: its Not sent row again, drawn from its record alone; its bytes stay on the shelf until the row is drawn
            // or opened. A record without its file's type draws as a file by its name.
            if (k.notSentFile) {
                val file = OutgoingFile(k.fileName ?: "File", k.fileType ?: "application/octet-stream", ByteArray(0), k.fileWidth, k.fileHeight, k.fileSeconds,
                    length = k.fileSize)
                texts += notSentFileRow(newLocal(), k.chatId, k.listId, k.at, operation, file, k.known.toSet(), k.refused?.ifEmpty { null })
                continue
            }
            // Not sent before the app ended: its Not sent row again. Nothing is asked of the server for it; it went nowhere.
            if (k.refused != null) {
                texts += PendingSend(newLocal(), k.chatId, k.text, k.replyTo, k.at, operation, Status.Failed, listId = k.listId, known = k.known.toSet(), answered = true,
                    kind = if (k.sendLater) SendKind.Later else SendKind.Now).apply {
                    reason = k.refused.ifEmpty { null }; refusedOnServer = k.refusedOnServer
                }
                continue
            }
            texts += PendingSend(newLocal(), k.chatId, k.text, k.replyTo, k.at, operation, Status.Unknown, listId = k.listId, known = k.known.toSet(), asked = k.left, left = k.left)
        }
        pending += texts
        for (row in texts.filter { laterFile(it) }) {
            host.shelve(row, shelfOf(row))
            // Gone from the shelf already: said at once, not only once it is drawn or opened.
            if (!withContext(Dispatchers.IO) { runCatching { store?.hasNotSentFiles(row.operationId) != false }.getOrDefault(true) }) unreadable(row)
        }
        sendsKept = kept
        sendsReady.complete(Unit)
        if (kept.isEmpty()) return
        log("live restored sends=${kept.size}")
        host.publishAll("recall")
        texts.filter { !it.refused }.forEach { scope.launch { settleRecalled(it) } }
        earlierBatches.toList().forEach { scope.launch { settleRecalledBatch(it) } }
    }

    private suspend fun settleRecalled(send: PendingSend) {
        if (!send.left) {
            drafts.ready()
            notSent(send, NOT_SENT_BEFORE, NOT_SENT_CLOSED)
            return
        }
        settle(send)
    }

    // Each part asked once the journal can be reached, its first word taken: a part it never heard of is not asked again, which would hold the rest.
    private suspend fun settleRecalledBatch(kept: KeptSend) {
        val answers = kept.operationIds.associateWith { journal.first(it, RECALL_WAITS) ?: return }
        fun went(operation: String) = answers[operation] is Journaled.Done
        fun refused(operation: String) = answers[operation] is Journaled.Refused
        val fileParts = if (kept.wordsApart) kept.operationIds.filter { it != kept.wordsOperation } else kept.operationIds
        val filesUnsure = fileParts.any { !went(it) && !refused(it) }
        val filesWent = kept.parts > 0 && fileParts.size >= kept.parts && fileParts.all(::went)
        val words = kept.wordsOperation?.takeIf { kept.text.isNotBlank() }
        // The words have an answer of their own: what became of the files says nothing of them.
        val wordsBack = kept.text.isNotBlank() && (words == null || words !in answers || refused(words))
        val wordsUnsure = words != null && words in answers && !went(words) && !refused(words)
        if (wordsBack) drafts.ready()
        when {
            filesUnsure -> host.notice(FILES_UNSURE)
            !filesWent -> host.notice(FILES_NOT_SENT)
        }
        if (wordsUnsure) {
            pending += PendingSend(newLocal(), kept.chatId, kept.text, null, kept.at, words!!, Status.Unknown, listId = kept.listId, known = kept.known.toSet(), asked = true, left = true)
            host.publish(listOf(kept.chatId), "recall")
        }
        // The words a row of their own, never left, before the batch's record goes: notSent puts them in the draft, or keeps that row and its record. Words
        // the journal refused are Not sent for its reason, and their row's Retry, Edit and Remove take its record away.
        val refusal = words?.let { answers[it] as? Journaled.Refused }
        val back = if (!wordsBack) null else PendingSend(newLocal(), kept.chatId, kept.text, null, kept.at, words ?: ProtocolSession.newOperationId(), Status.Unknown,
            listId = kept.listId, known = kept.known.toSet()).also { it.refusedOnServer = refusal != null; pending += it }
        earlierBatches.remove(kept)
        if (back == null) { keepSends(); return }
        notSent(back, NOT_SENT_BEFORE.takeIf { !filesUnsure && filesWent }, refusal?.let { it.message.ifBlank { COULD_NOT_SEND } } ?: NOT_SENT_CLOSED)
    }

    /**
     * Words certainly not sent: back in their draft, with [notice] said only once they are kept there, and only then is their record let go. Words
     * the draft can't take are Not sent on their row for [reason] (a refusal's own, where it was one), the only report, kept as any refusal is and never
     * given back again by itself. Taken apart from their batch first, so its record neither gives them back too nor drops them with itself.
     */
    suspend fun notSent(send: PendingSend, notice: String?, reason: String?) {
        if (send !in pending) return
        apart(send)
        settleWords(send, notice, reason)
    }

    /**
     * Words of a Send later that will not go at their time ([back]): the server would not keep them, or an Edit took them back for a screen that has left
     * . Back in their draft, with [notice] said once they are kept there; else Not sent on a row of their own for [reason], whose Edit puts them in the
     * draft and which has no Retry. [replyTo]: the message they answer, as the server knows it. True once they are kept on the phone in one or the other.
     */
    suspend fun notScheduled(back: LaterWords, replyTo: String?, notice: String?, reason: String?): Boolean {
        drafts.ready()
        val send = PendingSend(newLocal(), back.chatId, back.text, replyTo, now(), ProtocolSession.newOperationId(), listId = back.listId,
            known = host.outgoingHeld(back.chatId), kind = SendKind.Later)
        return settleWords(send, notice, reason, back.reply)
    }

    /**
     * Photos and files of a Send later that will not go at their time ([back]): the server would not keep them, or an Edit took them back for a screen that
     * has left. Each is Not sent on a row of its own for [reason], with Remove and no Retry, kept on the phone with its bytes until
     * the person removes it, as the words' row is. True once they are all kept on the phone.
     */
    suspend fun filesNotScheduled(back: LaterFiles, reason: String?): Boolean {
        val known = host.outgoingHeld(back.chatId)
        val rows = back.files.map { file ->
            notSentFileRow(newLocal(), back.chatId, back.listId, now(), ProtocolSession.newOperationId(), file, known, reason)
        }
        // Their bytes written, then the rows put in place, under the keep's own lock: no keep can write a record naming bytes not written yet, nor let
        // written bytes go before their rows are there to name them. A row whose bytes could not be written is shown, but never recorded.
        val unkept = HashSet<String>()
        sendsWrite.withLock {
            store?.let { store ->
                withContext(Dispatchers.IO) {
                    for (row in rows) runCatching { store.writeNotSentFiles(row.operationId, listOf(row.file!!)) }
                        .onFailure { log("live not_sent file unkept type=${it.javaClass.simpleName}"); unkept += row.operationId }
                }
            }
            unkeptFiles += unkept
            pending += rows
        }
        rows.forEach(host::holdPictures)
        host.publish(listOf(back.chatId), "send")
        return keepSends() && unkept.isEmpty()
    }

    // A Send later's file that will not go, kept as its Not sent row with its bytes, where they were written.
    private fun laterFile(send: PendingSend) = send.kind == SendKind.Later && send.file != null && send.operationId !in unkeptFiles
    // Rows whose bytes could not be written: never recorded, as a next start could not draw them.
    private val unkeptFiles = java.util.Collections.synchronizedSet(HashSet<String>())
    // Rows whose bytes could not be read when drawn or opened, by operation, with their records as they were: kept so (Remove lets them go), and read
    // again at the next start, while the row says it couldn't open its file.
    private val unreadFiles = HashMap<String, KeptSend>()

    // What the phone keeps of [send] for a next start: a send still open, refused words, or a Send later's file that will not go with what its row is
    // drawn by.
    private fun keptOf(send: PendingSend): KeptSend {
        val file = send.file?.takeIf { laterFile(send) }
        return KeptSend(listOf(send.operationId), send.listId, send.chatId, send.text, send.at, send.replyTo, left = send.left, known = send.known.toList(),
            refused = if (send.refused) send.reason.orEmpty() else null, refusedOnServer = send.refused && send.refusedOnServer, sendLater = send.kind == SendKind.Later,
            notSentFile = file != null, fileName = file?.name, fileType = file?.mimeType, fileSize = file?.length ?: 0, fileWidth = file?.width,
            fileHeight = file?.height, fileSeconds = file?.voiceSeconds)
    }

    // A Send later's file that will not go, Not sent on its row for [reason], with Remove and no Retry or Edit.
    private fun notSentFileRow(localId: String, chatId: String, listId: String, at: Instant, operationId: String, file: OutgoingFile, known: Set<String>,
        reason: String?) = PendingSend(localId, chatId, "", null, at, operationId, Status.Failed, file = file, listId = listId, known = known, answered = true,
        kind = SendKind.Later).apply { this.reason = reason }

    // A recalled file read from the shelf each time its row is drawn or opened: whole to open it or draw a photo, only its still to draw a clip.
    // One that can't be read says so on its row, which keeps Remove, and its record stays as it was: nothing kept on the phone is out of sight.
    // A clip kept with no still has nothing to draw, and is not unreadable for that.
    private fun shelfOf(row: PendingSend) = object : ShelvedFile {
        override suspend fun file() = shelfRead(row) { store?.readNotSentFiles(row.operationId)?.singleOrNull() }
        override suspend fun still() = shelfRead(row) { store?.readNotSentStill(row.operationId) }?.bytes
    }

    private suspend fun <T : Any> shelfRead(row: PendingSend, read: () -> T?): T? {
        val got = withContext(Dispatchers.IO) { runCatching(read).getOrNull() }
        if (got == null) withContext(scope.coroutineContext.minusKey(kotlinx.coroutines.Job)) { unreadable(row) }
        return got
    }

    // Its row says it couldn't open the file, drawn as a file card by its name, which a blank photo or clip tile would not show.
    private fun unreadable(row: PendingSend) {
        val at = pending.indexOf(row)
        if (at < 0 || row.operationId in unreadFiles) return
        log("live not_sent file unread")
        unreadFiles[row.operationId] = keptOf(row)
        val file = row.file!!
        pending[at] = notSentFileRow(row.localId, row.chatId, row.listId, row.at, row.operationId,
            OutgoingFile(file.name, "application/octet-stream", ByteArray(0), length = file.length), row.known, FILE_UNREADABLE)
        host.publish(listOf(row.chatId), "send")
    }

    // The one way words certainly not sent are settled: in the draft once it keeps them, else on their Not sent row. True once they are kept on the phone in
    // one or the other. Drafts' NotKept leaves the words in the draft in memory as well as on the row: a copy too many, rather than none.
    private suspend fun settleWords(send: PendingSend, notice: String?, reason: String?, reply: DraftReply? = null): Boolean {
        if (drafts.giveBack(send.listId, send.chatId, send.text, reply) == DraftBack.Kept) {
            pending.remove(send)
            send.answered = true
            host.publish(listOf(send.chatId), "send")
            // Said once the record is gone too, so an app ended between the two never says it again at the next start.
            keepSends()
            notice?.let(host::notice)
            return true
        }
        if (!send.refused) { move(send, Status.Failed); send.reason = reason }
        send.answered = true
        if (send !in pending) pending += send
        host.publish(listOf(send.chatId), "send")
        return keepSends()
    }

    /**
     * Takes a send still showing May not have sent, a file or album that certainly did not, or one Not confirmed yet, off this phone at the person's word.
     * It says nothing of the send, and asks nothing of the server. A failed file held its bytes, and the photos drawn from them, for as long as the app ran.
     * An album or a file with no receipt is never matched to a copy by its look (Outbox.match), so Not confirmed yet it can stand beside its own copy.
     */
    fun dismissSend(localId: String) = scope.launch {
        val send = pending.firstOrNull { it.localId == localId && (it.status == Status.Unknown || it.status == Status.Failed || it.status == Status.Unconfirmed && !it.words) } ?: return@launch
        pending.remove(send)
        send.answered = true
        host.forgetPictures(send)
        // One whose bytes couldn't be read goes too: its record no longer names them, and the next keep lets them go.
        unreadFiles.remove(send.operationId)
        host.publish(listOf(send.chatId), "send")
        keepSends()
        // Removed from its Not sent row: dealt with, so the server's record of it goes for every device too.
        if (send.refused) refusalSettled(send)
    }

    // ---- Not sent, on its own row----
    //
    // A send certainly not made stays in the conversation as its row, Not sent with why, Retry, Edit for words and Remove: the only place it is reported, with
    // no notice beside it and nothing put back in the message box. Retry is only ever the person's tap; nothing here sends again by itself, and a send whose
    // outcome is unknown is never offered it.

    // Certainly not sent, for [reason]: its row says so and offers Retry. [onServer]: the server refused it, so it holds a record for every device.
    suspend fun refuse(send: PendingSend, reason: String, onServer: Boolean) {
        move(send, Status.Failed)
        send.reason = reason
        send.refusedOnServer = onServer
        send.answered = true
        apart(send)
        host.publish(listOf(send.chatId), "send")
        // Words kept as their row: unkept (the phone couldn't write), they go back to the draft rather than living only in memory. Not a row Retried or
        // Removed meanwhile: its words are on their way again, or the person let them go.
        if (!keepSends() && send.words && send in pending) settleWords(send, COULD_NOT_KEEP, reason)
    }

    // Words that went apart from files are kept as their own row from here, not as the batch's words: the batch would have given them back to the draft at
    // the next start as well, or dropped them with itself once its files were answered for.
    private fun apart(send: PendingSend) {
        send.batch?.takeIf { send.words }?.letGo(send.operationId) ?: return
        send.batch = null
    }

    private fun canRetry(send: PendingSend) = send.refused && send.kind == SendKind.Now && !send.taken && send in pending &&
        (send.words && send.text.isNotEmpty() || send.file != null || send.album != null)

    /**
     * Retry on a Not sent row: the same message again as the same row, moved to the end of the conversation, under a new operation. Once per tap: the row
     * is Sending before anything can run between, so a second tap finds nothing to retry. Written down before anything is asked, in place of the refusal,
     * so a next start never finds the refusal (with its Retry) of a message that went; unwritten, the refusal stays as it was and nothing is sent. Its
     * refusal is settled (its server record goes).
     */
    fun retrySend(localId: String) = scope.launch {
        val old = pending.firstOrNull { it.localId == localId }?.takeIf(::canRetry) ?: return@launch
        val now = now()
        val operationId = ProtocolSession.newOperationId()
        // Files go up again as one send of their own, kept as a batch (their bytes are not kept between runs, as for any file send).
        val batch = if (old.words) null else FileBatch(old.listId, old.chatId, old.text, now, old.album?.size ?: 1)
        // Never marked as possibly left before it is written so: leaving() writes it just before it is asked.
        val again = PendingSend(old.localId, old.chatId, old.text, old.replyTo, now, operationId, file = old.file, album = old.album, route = old.route,
            listId = old.listId, known = host.outgoingHeld(old.chatId), batch = batch, deadline = now.plusMillis(sendWaitMillis))
        pending[pending.indexOf(old)] = again
        batch?.let { it.queue(listOf(again)); batches += it }
        host.publish(listOf(again.chatId), "send")
        if (!keepSends()) {
            pending[pending.indexOf(again)] = old
            batch?.let { batches -= it }
            host.publish(listOf(old.chatId), "send")
            host.notice(COULD_NOT_KEEP_RETRY)
            return@launch
        }
        log("live send retry kind=${if (old.album != null) "album" else if (old.file != null) "file" else "text"}")
        // The file's earlier batch no longer answers for it, nor for the caption that now goes with the retry: at a next start it would have put a caption
        // that went back in the draft, and said a photo that went had not.
        old.batch?.let { earlier ->
            if (earlier.letGo(old.operationId)) earlier.parts = (earlier.parts - 1).coerceAtLeast(0)
            keepSends()
        }
        refusalSettled(old)
        if (again.words) deliver(again) else deliverFiles(again)
        host.publish(listOf(again.chatId), "send")
        keepSends()
    }

    /**
     * Edit on a refused text's row: its words (and the message they answered) back in that conversation's draft, and the row gone. The row is taken first,
     * before anything can wait: a Retry tapped meanwhile finds nothing to send, so the words never both go and wait in the box.
     */
    fun editNotSent(localId: String) = scope.launch {
        val send = pending.firstOrNull { it.localId == localId && it.refused && it.words && !it.taken } ?: return@launch
        send.taken = true
        host.publish(listOf(send.chatId), "send")
        val reply = send.replyTo?.let { real -> DraftReply(host.shownId(real), null, send.chatId) }
        // The draft safe on the phone before the row's record goes; unkept, the row stays (without Retry), and the words with it.
        when (drafts.giveBack(send.listId, send.chatId, send.text, reply, via = send.chatId)) {
            DraftBack.Kept -> {}
            DraftBack.NotFiled -> { send.taken = false; host.publish(listOf(send.chatId), "send"); host.notice(NOT_READY); return@launch }
            DraftBack.NotKept -> return@launch
        }
        pending.remove(send)
        host.publish(listOf(send.chatId), "send")
        keepSends()
        refusalSettled(send)
    }

    /** Whether a Not sent row offers Retry: a refusal certain, with something still to send. */
    fun notSentOf(send: PendingSend): NotSent? =
        if (!send.refused) null else NotSent(send.reason, canRetry(send), send.words && send.text.isNotEmpty() && !send.taken, send.localId, album = send.album != null)

    // The operations of every send this run asked of the server: their outcome is on their own rows, so the banner leaves out the server's records of them,
    // which would report a refused photo again beside its row, and keep reporting it after a Retry went. Other devices still show them.
    private val namedHere = HashSet<String>()
    private fun madeHere(operationId: String) = operationId in namedHere || pending.any { it.operationId == operationId }
    // Records whose dismissal didn't reach the server: tried again at each change of the shared rows that still holds them, and at each new connection,
    // never in a loop of their own.
    private val owedDismissals = HashSet<String>()
    // Dismissals being asked now: one at a time for each record.
    private val dismissing = HashSet<String>()
    // Banner records being dismissed, or dismissed: not drawn again while the server's removal is on its way.
    private val dismissedNotes = HashSet<String>()

    // A refused send retried, removed or taken back to edit is dealt with: the server's record goes for every device. A record not written yet is retired by
    // the same call, so it never appears.
    private fun refusalSettled(send: PendingSend) {
        if (!send.refusedOnServer) return
        send.refusedOnServer = false
        val name = send.operationId
        owedDismissals += name
        scope.launch { dismissRecord(name) }
    }

    // outbox.dismiss for [operationId], under an operation of its own: the server removes its record, for every device, and asks no service for anything.
    // False when it didn't, or one for the same record is already being asked.
    private suspend fun dismissRecord(operationId: String): Boolean {
        if (!dismissing.add(operationId)) return false
        val ask = ProtocolSession.newOperationId()
        return try {
            port.dismiss(ask, operationId, now().plusSeconds(DISMISS_WAIT_S))
            owedDismissals.remove(operationId)
            log("live outbox dismiss outcome=done")
            true
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            log("live outbox dismiss outcome=failed type=${e.javaClass.simpleName}")
            false
        } finally {
            dismissing.remove(operationId)
        }
    }

    // At a change of the shared rows, or a new connection: the owed dismissals whose record is there now, once each.
    private var owedTried = -1L

    /** A new connection: the owed dismissals are tried again, whatever the shared rows did. */
    fun owedAgain() { owedTried = -1L }
    fun dismissOwed(view: SharedView, version: Long) {
        if (owedDismissals.isEmpty() || owedTried == version) return
        owedTried = version
        val there = view.unsettled.mapTo(HashSet()) { it.operationId }
        owedDismissals.filter { it in there && it !in dismissing }.forEach { name -> scope.launch { dismissRecord(name) } }
    }

    // The server's records for [ids] that this phone doesn't show on a row of its own: the banner above the message box.
    fun notesOf(ids: Collection<String>, view: SharedView): List<SendNote> =
        view.unsettled.filter { it.chatId in ids && it.operationId !in dismissedNotes && !madeHere(it.operationId) }
            .map { SendNote(it.operationId, it.createdAt, it.refused, it.scheduledId != null) }.sortedBy { it.at }

    /**
     * The banner's Dismiss: the records it showed ([operationIds], as drawn) go from the server, for every device; one that came after it was drawn is not
     * the person's to dismiss yet. One that can't be reached stays, to be dismissed again.
     */
    fun dismissSendNotes(operationIds: List<String>) = scope.launch {
        val names = operationIds.filter { it !in dismissedNotes }.distinct()
        if (names.isEmpty()) return@launch
        dismissedNotes += names
        host.publishAll("send")
        val failed = names.filter { !dismissRecord(it) }
        if (failed.isEmpty()) return@launch
        dismissedNotes -= failed.toSet()
        host.publishAll("send")
    }

    // A text already shown as on its way, asked of the server once under its operation. It waits for a connection only so long: past that it is Not sent on its row,
    // with Retry, rather than going by itself whenever the app next connects.
    suspend fun deliver(send: PendingSend) {
        val chatId = send.chatId
        try {
            val receipt = port.sendText(send) { leaving(send) }
            // A receipt it can't look the copy up by (another conversation's, no id) went all the same: its copy is found by its words.
            if (SendReading.of(chatId, receipt).kind == SendReading.Kind.Receipt) sent(send, receipt) else accepted(send)
        } catch (e: NoConnectionInTime) {
            refuse(send, NO_CONNECTION, onServer = false)
        } catch (e: CouldNotKeep) {
            notSent(send, COULD_NOT_KEEP, COULD_NOT_KEEP_TO_SEND)
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            // Read as the PC reads it (SendReading): "done" went and is never offered again, a doubt is never refused.
            when ((SendReading.of(e) ?: throw e).kind) {
                SendReading.Kind.Unknown -> { move(send, Status.Unknown); scope.launch { settle(send) } }
                SendReading.Kind.Refused -> refuse(send, (e as? ServerRefused)?.error?.message?.ifBlank { null } ?: COULD_NOT_SEND, onServer = true)
                SendReading.Kind.Accepted, SendReading.Kind.Receipt -> accepted(send)
            }
        }
        host.publish(listOf(chatId), "send")
    }

    /**
     * Files and words pressed together ([pressed]), going out as [plan] has them: each piece a send of its own, kept on the phone as one batch, then the
     * files in order and the words last. The batch is kept before [plan] is asked, which can wait on the server a moment, and [draftGone] runs once it
     * is, for the draft to let go of the words: the composer's emptied draft is saved meanwhile, so the words are always in one or the other.
     * Unkept, they stay in the draft as well as going: a copy too many, rather than none.
     */
    suspend fun sendFiles(pressed: FilesPressed, plan: suspend () -> SendPlan, draftGone: () -> Unit) {
        val (listId, chatId) = pressed.listId to pressed.chatId
        val batch = FileBatch(listId, chatId, pressed.words.orEmpty(), pressed.at, pressed.files.size)
        batches += batch
        if (keepSends()) draftGone()
        val known = host.outgoingHeld(chatId)
        val by = pressed.at.plusMillis(sendWaitMillis)
        val sends = plan().laidOut(pressed.files, pressed.words, pressed.wordsLocal, pressed.at).map { piece ->
            val words = piece.file == null && piece.album == null
            PendingSend(piece.local, chatId, piece.text, null, piece.at, ProtocolSession.newOperationId(), file = piece.file, album = piece.album,
                route = pressed.route, listId = listId, known = known, batch = batch, deadline = if (words) piece.at else by)
        }
        batch.queue(sends)
        pending += sends
        keepSends()
        host.publish(listOf(chatId), "send")
        val (fileSends, wordSends) = sends.partition { !it.words }
        for ((i, send) in fileSends.withIndex()) {
            // Its wait starts when the one before it is done: uploading the earlier ones is not waiting for a connection.
            if (i > 0) send.deadline = now().plusMillis(sendWaitMillis)
            deliverFiles(send)
            host.publish(listOf(chatId), "send")
        }
        // The words wait on the files, so the other person reads them last. A caption whose file was refused stays on that file's Not sent row and goes with
        // it on Retry, as the PC keeps it. Photos of an album certainly not sent give its words back to the composer, as the PC does
        // (textReturned), with nothing said beyond the album's own row; an uncertain album still sends them, since it may have reached the person.
        wordSends.singleOrNull()?.let { text ->
            if (fileSends.any { it.album != null && it.status == Status.Failed }) {
                notSent(text, null, null)
            } else {
                text.deadline = now().plusMillis(sendWaitMillis)
                deliver(text)
            }
        }
        keepSends()
    }

    // A file's or an album's send, from its upload to the service's answer, settled as any send is.
    private suspend fun deliverFiles(send: PendingSend) {
        try {
            when (val gone = files.go(send, sendWaitMillis) { leaving(send) }) {
                is FileGone.Sent -> sent(send, gone.receipt)
                is FileGone.NotSent -> refuse(send, gone.reason, onServer = false)
            }
        } catch (e: Exception) {
            fileSendFailed(send, e)
        }
    }

    // How a file's or an album's send ended other than in a receipt: certainly not sent (on its row, with Retry), went after all, or unknown (asked of the
    // server's journal, never sent again).
    private suspend fun fileSendFailed(send: PendingSend, e: Exception) {
        when (e) {
            is CancellationException -> throw e
            is NoConnectionInTime -> refuse(send, NO_CONNECTION, onServer = false)
            is CouldNotKeep -> refuse(send, COULD_NOT_KEEP_TO_SEND, onServer = false)
            is OutcomeUnknown -> { move(send, Status.Unknown); scope.launch { settle(send) } }
            is ServerRefused -> if (e.error.done) accepted(send) else refuse(send, e.error.message.ifBlank { COULD_NOT_SEND_FILE }, onServer = true)
            is kotlinx.serialization.SerializationException -> accepted(send)
            else -> throw e
        }
    }

    // The service took it. Still Sending, as the PC shows it (a receipt alone is never Sent): what it says of it is its own copy's, once that is found.
    fun sent(send: PendingSend, receipt: SendReceipt) {
        send.receiptId = receipt.pendingMessageId
        move(send, Status.Sending)
        send.answered = true
        scope.launch { keepSends() }
        host.alias(receipt.pendingMessageId, send.localId)
        // An album the service took as one message per photo (Messenger's): the receipt names each, in order. Each copy is shown under the id its tile
        // already has, so the collage keeps its place and nothing on the screen changes when they arrive.
        val ids = receipt.pendingMessageIds?.takeIf { it.size > 1 }
        if (ids != null && send.album != null && ids.size == send.album.size) {
            send.receiptIds = ids
            ids.forEachIndexed { i, id -> host.alias(id, if (i == 0) send.localId else send.localId + ALBUM_PART + i) }
        }
        scope.launch { confirm(send) }
    }

    // It went, with no receipt to look its copy up by: still Sending until its copy is matched by its words, and Not confirmed yet if none comes.
    private fun accepted(send: PendingSend) {
        move(send, Status.Sending)
        send.answered = true
        scope.launch { keepSends() }
        scope.launch {
            sleep(UNCONFIRMED_AFTER_MS)
            if (send in pending && send.status == Status.Sending) { move(send, Status.Unconfirmed); host.publishAll("send") }
        }
    }

    // The server's copy of a send, read as the PC's outbox reads it (at once, at 2, 4 and 6 s, then at 30, 60 and 120 s) in case its event is slow. None
    // found by then, it says Not confirmed yet; it is never sent again.
    private suspend fun confirm(send: PendingSend) {
        // The bound includes the reads: with 120 s between lookups alone, a missing album photo would stay Sending far longer on a slow or lost path.
        withTimeoutOrNull(confirmationMillis) {
            for (wait in listOf(0L, 2000L, 2000L, 2000L, 24_000L, 30_000L, 60_000L)) {
                sleep(wait)
                if (send !in pending) return@withTimeoutOrNull
                val ids = send.receiptIds ?: listOf(send.receiptId ?: return@withTimeoutOrNull)
                // An album's photos each looked up, until all are here: the collage changes only once every one of them is the service's.
                if (!host.lookUp(send.chatId, ids)) continue
            }
        }
        if (send in pending && send.status == Status.Sending) { move(send, Status.Unconfirmed); host.publish(listOf(send.chatId), "send") }
    }

    internal var confirmationMillis = UNCONFIRMED_AFTER_MS

    // What became of a send whose answer was lost, asked of the server's journal now and a few times after (a send still running there is asked again):
    // done, failed, or still unknown. Never sent again.
    suspend fun settle(send: PendingSend) {
        // Never asked: the journal has nothing of it, and what it holds under the same operation (a batch's refused words given back) is not its answer.
        if (!send.asked) return
        // Dismissed, or settled by another of these, while it was being asked: nothing more.
        when (val said = journal.ask(send.operationId, SETTLE_WAITS) { send in pending && send.status == Status.Unknown }) {
            is Journaled.Done -> {
                val receipt = said.answer(SendReceipt.serializer())
                if (receipt != null) sent(send, receipt) else accepted(send)
                host.publishAll("send")
            }
            is Journaled.Refused -> {
                // Certainly not sent after all: Not sent on its row, with Retry, as any refusal is.
                refuse(send, said.message.ifBlank { if (send.words) COULD_NOT_SEND else COULD_NOT_SEND_FILE }, onServer = true)
                host.publishAll("send")
            }
            Journaled.Unknown -> {}
        }
    }

    companion object {
        /** A lost answer asked of the journal at once, then 2, 5, 15 and 60 seconds apart; a recalled batch's parts until it can be reached, 5, 15 and 60 apart. */
        private val SETTLE_WAITS = listOf(0L, 2000L, 5000L, 15_000L, 60_000L)
        private val RECALL_WAITS = listOf(0L, 5_000L, 15_000L, 60_000L)

        // Sending: answered (a receipt keeps it Sending until its copy comes), lost (Unknown), refused (Failed), or no copy in time (Unconfirmed). Unknown:
        // settled by the journal either way, or still unknown. Failed and Unconfirmed are where a send ends: a Not sent row's Retry is a send of its own, and
        // one that went is never sent again.
        private val MOVES = mapOf(
            Status.Sending to setOf(Status.Sending, Status.Unknown, Status.Failed, Status.Unconfirmed),
            Status.Unknown to setOf(Status.Sending, Status.Unknown, Status.Failed),
        )
    }
}
