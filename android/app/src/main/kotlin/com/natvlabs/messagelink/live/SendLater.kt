package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.live.LiveInbox.Companion.COULD_NOT_CHANGE_SCHEDULED
import com.natvlabs.messagelink.live.LiveInbox.Companion.COULD_NOT_SCHEDULE
import com.natvlabs.messagelink.live.LiveInbox.Companion.SCHEDULED_CHANGED
import com.natvlabs.messagelink.live.LiveInbox.Companion.SCHEDULED_COULD_NOT_KEEP
import com.natvlabs.messagelink.live.LiveInbox.Companion.SCHEDULED_EDIT_COPY
import com.natvlabs.messagelink.live.LiveInbox.Companion.SCHEDULED_EDIT_COPY_FILES
import com.natvlabs.messagelink.live.LiveInbox.Companion.SCHEDULED_FILES_LOST
import com.natvlabs.messagelink.live.LiveInbox.Companion.SCHEDULED_FILES_UNREAD
import com.natvlabs.messagelink.live.LiveInbox.Companion.SCHEDULED_FILES_WAIT
import com.natvlabs.messagelink.live.LiveInbox.Companion.SCHEDULED_GONE
import com.natvlabs.messagelink.live.LiveInbox.Companion.SCHEDULED_GONE_COPY
import com.natvlabs.messagelink.live.LiveInbox.Companion.SCHEDULED_NO_ANSWER
import com.natvlabs.messagelink.live.LiveInbox.Companion.SCHEDULED_ON_ITS_WAY
import com.natvlabs.messagelink.live.LiveInbox.Companion.SCHEDULED_PARTLY_COPY
import com.natvlabs.messagelink.live.LiveInbox.Companion.SCHEDULED_STILL_ASKING
import com.natvlabs.messagelink.model.DraftReply
import com.natvlabs.messagelink.model.OutgoingFile
import com.natvlabs.messagelink.model.Scheduled
import com.natvlabs.messagelink.protocol.MessageAttachment
import com.natvlabs.messagelink.protocol.Methods
import com.natvlabs.messagelink.protocol.OpStatus
import com.natvlabs.messagelink.protocol.OutcomeUnknown
import com.natvlabs.messagelink.protocol.ProtocolSession
import com.natvlabs.messagelink.protocol.ScheduledAnswer
import com.natvlabs.messagelink.protocol.ScheduledCommandParams
import com.natvlabs.messagelink.protocol.ScheduledCreateParams
import com.natvlabs.messagelink.protocol.ScheduledFile
import com.natvlabs.messagelink.protocol.ScheduledFiles
import com.natvlabs.messagelink.protocol.ScheduledStatus
import com.natvlabs.messagelink.protocol.ScheduledUpload
import com.natvlabs.messagelink.protocol.ServerRefused
import com.natvlabs.messagelink.protocol.UploadRef
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.async
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import java.time.Instant

/** The server's side of Send later (the inbox's session; an in-memory server in the checks). */
internal interface SendLaterPort {
    /** scheduled.create under [params]' operation; with files, only on a connection that keeps them (protocol 37), as an older server would keep the words alone. */
    suspend fun create(params: ScheduledCreateParams): ScheduledAnswer
    /** One of scheduled.edit, cancel and sendNow ([method]) under [params]' operation. */
    suspend fun command(method: String, params: ScheduledCommandParams): ScheduledAnswer
    /** What the server's journal says became of [operationId] (ops.status). */
    suspend fun status(operationId: String): OpStatus
    /** [file]'s bytes up under a handle, with a send's wait for a connection; thrown when they are not all up. */
    suspend fun upload(file: OutgoingFile): UploadRef
    /** A scheduled file's bytes whole, as the server holds them; null when they could not all be read. */
    suspend fun readWhole(attachment: MessageAttachment): ByteArray?
}

/**
 * Words of a Send later that will not go at their time ([SendLaterHost.wordsBack]): what the list shows them under, the conversation they were to go
 * through, and the message they answer, as a draft holds it.
 */
internal class LaterWords(val listId: String, val chatId: String, val text: String, val reply: DraftReply?)

/** Photos and files of a Send later that will not go at their time ([SendLaterHost.filesBack]): where the list shows them, and the conversation they were to go through. */
internal class LaterFiles(val listId: String, val chatId: String, val files: List<OutgoingFile>)

/** What the inbox does for Send later: draw, say a word, give words and files back, and draw a file from the phone's bytes while it has them. */
internal interface SendLaterHost {
    fun publish(why: String)
    fun notice(words: String)
    /** The draft of [listId] goes, as a send's does: its words are the stand-in's now. */
    fun clearDraft(listId: String)
    /**
     * [back] will not go at its time: back in its draft, with [notice] said once it is kept there; else Not sent on a row of its own for [reason], with Edit
     * and Remove and no Retry (Sends.notScheduled). True once the words are kept on the phone in one or the other.
     */
    suspend fun wordsBack(back: LaterWords, notice: String?, reason: String?): Boolean
    /**
     * [back]'s photos and files will not go at their time: each Not sent on a row of its own for [reason], with Remove and no Retry (Sends.filesNotScheduled).
     * True once they are all kept on the phone.
     */
    suspend fun filesBack(back: LaterFiles, reason: String?): Boolean
    /** [file] drawn from the phone's own bytes under [key] (a stand-in's file by its place), until [release]. */
    fun hold(key: String, file: OutgoingFile)
    /** The phone's bytes held under [key] go; a photo's stay drawn, so the server's row shows it without reading it back. */
    fun release(key: String, file: OutgoingFile)
    /** The bytes the phone has under [key]: held, or drawn lately. */
    fun bytesOf(key: String): ByteArray?
    /** A video's still for [key]: the one picked with it, or one made from [video]. */
    fun posterOf(key: String, video: ByteArray): ByteArray?
    /** The server's row [rowId] as the replica holds it now, and the rev it was drawn at. */
    fun row(rowId: String): ScheduledRow?
    fun rev(rowId: String): Long
    /** The id the thread shows a message of the server's under. */
    fun shownId(real: String): String
}

/**
 * Where a stand-in stands. [Asking]: its create is on its way, or its lost answer is being asked of the journal. [Unconfirmed]: the server never said whether
 * it kept the message, so it waits for the person (Try again, Edit, Cancel). [Replacing]: Try again with files, its first id being closed for good before a
 * new message is asked for. [Closing]: Edit or Cancel, its id being closed; Edit under the same operation Try again with files closes it under, so the two
 * never both take it; still drawn as not confirmed. A stand-in [Replacing] or [Closing] is settled by its command alone, never by the
 * journal or a row arriving meanwhile. Only an [Unconfirmed] one takes a person's command; the others are still being asked about. [Returning]: the
 * server will not keep it, and its words are going back; it goes once they are kept on the phone, and is no longer drawn, as they are shown where they go.
 */
internal enum class StandInState { Asking, Unconfirmed, Replacing, Closing, Returning }

/** A stand-in's photos and files: [Held], their bytes on this phone (none for words alone); [Lost], how many it had when the app ended before the server answered and their kept copy (InboxMemory.readStandInFiles) could not be read. */
internal sealed interface StandInFiles {
    val count: Int
    data class Held(val files: List<OutgoingFile>) : StandInFiles { override val count get() = files.size }
    data class Lost(override val count: Int) : StandInFiles
}

/**
 * A message asked of the server to keep, drawn under the row id its operation gives it ([rowId]) until the server's row is in the replica. Its words come
 * back to [listId]'s draft, and its files to the composer, when the server will not keep it.
 */
internal class StandIn(
    val operationId: String, val listId: String, val chatId: String, val text: String, val due: Instant, val replyTo: String?, val files: StandInFiles,
    state: StandInState,
) {
    val rowId = ScheduledStatus.idOf(operationId)
    /** Changed only by [SendLater.move]. */
    var state = state
        internal set
    /**
     * A discard of it (Edit, Cancel, Try again with files) is being asked, or went, or may have, with nobody able to say what it took: the server may hold
     * nothing of it now, so its create's journal saying done does not settle it, nor let its files go. Only its row, a command's answer or
     * the person does. Set and written before the discard is asked.
     */
    @Volatile var mayBeClosed = false
        internal set
    /** The files whose bytes are on this phone. */
    val held: List<OutgoingFile> get() = (files as? StandInFiles.Held)?.files.orEmpty()
    /** How it is drawn: Scheduling… while asked about, not confirmed once it waits for the person. */
    val shown: Scheduled get() = if (state == StandInState.Unconfirmed || state == StandInState.Closing) Scheduled.Unconfirmed else Scheduled.Scheduling
    /** Its files as a row names them, by place. */
    val drawnFiles: List<Pair<Int, ScheduledFile>> get() = held.mapIndexed { place, file -> place to scheduledFileOf(file) }
}

/**
 * A kept message taken back for the composer: its words, the conversation it was to go through ([chatId], which a merge's composer sends with), and
 * the message it answered as the composer's reply. Without the reply, Send later would go as a plain message.
 * [files]: the photos and files still to go with it (protocol 37), read back from the server before it was asked.
 */
data class TakenBack(
    val text: String, val chatId: String?, val reply: DraftReply?, val files: List<OutgoingFile> = emptyList(),
    /** What was said with it where it is a copy (the original may still send, or may have partly gone): its files' Not sent rows say it too, if nobody takes them. */
    val said: String? = null,
)

/**
 * Send later on the phone: the stand-ins from Send later until the server's row or answer settles them, kept on the phone (sealed with the list)
 * so an app ended first shows them again, and Edit, Cancel and Send now on them and on the server's rows. A create whose outcome is uncertain is never
 * asked again by itself: [create] runs only for a Send later just pressed and a Try again the person tapped, and a stand-in's discard asks the server to
 * close its id (rev 0), never to make it. The inbox uploads, draws the rows and gives the words back; the server keeps and sends the messages.
 */
internal class SendLater(
    private val port: SendLaterPort, private val host: SendLaterHost, private val store: InboxMemory?, private val scope: CoroutineScope,
    private val log: (String) -> Unit = {}, private val sleep: suspend (Long) -> Unit = { delay(it) },
) {
    private val standIns = java.util.concurrent.ConcurrentHashMap<String, StandIn>()
    private val journal = Journal(port::status, sleep)
    /** How long a command whose answer was lost asks the journal, the waits between asks included, before it says no answer. */
    internal var journalMillis = COMMAND_JOURNAL_MS

    // The one place a stand-in's state changes, and only along a move it can make (MOVES); any other is said and refused.
    // Synchronized on the stand-in, so two presses at once can't both claim it.
    private fun move(standIn: StandIn, to: StandInState): Boolean = synchronized(standIn) {
        if (to !in MOVES[standIn.state].orEmpty()) { log("live scheduled move refused from=${standIn.state} to=$to"); return@synchronized false }
        standIn.state = to
        true
    }

    // Only a stand-in waiting for the person takes a command; one still being asked about is said so, and nothing is asked.
    private fun waiting(standIn: StandIn) = (standIn.state == StandInState.Unconfirmed).also { if (!it) host.notice(SCHEDULED_STILL_ASKING) }

    // A command that changes the stand-in's state takes it from waiting at once, in one step: a second press finds it taken.
    private fun claim(standIn: StandIn, to: StandInState) = synchronized(standIn) {
        standIn.state == StandInState.Unconfirmed && move(standIn, to)
    }.also { if (!it) host.notice(SCHEDULED_STILL_ASKING) }

    /**
     * Asks the server to keep [text] for [due] in what the list shows as [listId], through [chatId]. Drawn at once as Scheduling…; the server's row, which
     * every device draws, replaces it. The draft goes, as a send's does. [files] (protocol 37) go up when it is asked.
     */
    suspend fun schedule(listId: String, chatId: String, text: String, due: Instant, replyTo: String?, files: List<OutgoingFile>) {
        val standIn = stand(listId, chatId, text, due, replyTo, files)
        host.clearDraft(listId)
        host.publish("schedule")
        keepFiles(standIn)
        create(standIn.rowId)
    }

    // Its files kept on the phone before anything is asked, so the app ending before the server answers loses none of them, and Try again and
    // Edit still have them. One that can't be kept is held in memory alone. Under the files' lock, with the stand-ins gone judged inside it,
    // so the writer never takes files a stand-in is still writing.
    private suspend fun keepFiles(standIn: StandIn) {
        val store = store ?: return
        if (standIn.held.isEmpty()) return
        withContext(Dispatchers.IO) { filesLock.withLock { runCatching { store.writeStandInFiles(standIn.operationId, standIn.held) } } }
            .onFailure { log("live scheduled files unkept type=${it.javaClass.simpleName}") }
    }

    private val filesLock = kotlinx.coroutines.sync.Mutex()
    // A stand-in whose files are written before it is put in place (Try again with files): they are not a gone stand-in's.
    private val unplaced: MutableSet<String> = java.util.concurrent.ConcurrentHashMap.newKeySet()

    // A new stand-in under a new operation, its files drawn from the phone's own bytes under the ids the server's row names them by, so it and then the row
    // show them at once.
    private fun stand(listId: String, chatId: String, text: String, due: Instant, replyTo: String?, files: List<OutgoingFile>): StandIn =
        made(listId, chatId, text, due, replyTo, files).also { swap(null, it) }

    private fun made(listId: String, chatId: String, text: String, due: Instant, replyTo: String?, files: List<OutgoingFile>) =
        StandIn(ProtocolSession.newOperationId(), listId, chatId, text, due, replyTo, StandInFiles.Held(files), StandInState.Asking)

    private fun unstand(rowId: String): StandIn? = standIns[rowId]?.takeIf { swap(it, null) }

    // The stand-in [rowId] when no command holds it (Replacing, Closing): one that does is settled by its command alone.
    private fun free(rowId: String) = standIns[rowId]?.takeIf { it.state == StandInState.Asking || it.state == StandInState.Unconfirmed }

    // [old] goes and [new] comes in one write of the kept list: an app ended between two writes would keep both, or neither.
    // False when [old] had gone already.
    private fun swap(old: StandIn?, new: StandIn?): Boolean {
        if (old != null && !standIns.remove(old.rowId, old)) return false
        old?.held?.forEachIndexed { place, file -> host.release(ScheduledFiles.idOf(old.rowId, place), file) }
        if (new != null) {
            new.held.forEachIndexed { place, file -> host.hold(ScheduledFiles.idOf(new.rowId, place), file) }
            standIns[new.rowId] = new
        }
        keep()
        return true
    }

    private var read = false
    private val changed = Channel<Unit>(Channel.CONFLATED)
    private var writer: Job? = null

    // The stand-ins, kept on the phone (sealed with the list) once the last run's have been read back, by one writer.
    private fun keep() {
        store ?: return
        if (!read) return
        if (writer == null) writer = scope.launch(Dispatchers.IO) { for (x in changed) persist() }
        changed.trySend(Unit)
    }

    // The list and the files as the stand-ins are now, in one pass under the files' lock: the files kept are never fewer than the list written names, and a
    // stand-in's files still being written wait for it.
    // True once the list is written.
    private suspend fun persist(): Boolean {
        val store = store ?: return true
        return filesLock.withLock {
            // Copied through toArray, which a concurrent map keeps consistent: toList reads the size first, and with one stand-in calls next() on an
            // iterator that is empty if it went meanwhile (NoSuchElementException, seen in a test run).
            val now = ArrayList(standIns.values)
            val wrote = runCatching { store.writeStandIns(now.map { KeptStandIn(it.operationId, it.listId, it.chatId, it.text, it.due, it.replyTo, it.files.count, it.mayBeClosed) }) }.isSuccess
            runCatching { store.keepStandInFiles(now.mapTo(HashSet(unplaced)) { it.operationId }) }
            wrote
        }
    }

    /**
     * Asks the server had not answered when the app last ended: back as not confirmed (Try again, Edit or Cancel) with the files kept for them, and asked of
     * the journal. Files that can't be read whole are lost.
     */
    suspend fun recall() {
        val store = store ?: return
        val kept = withContext(Dispatchers.IO) {
            runCatching { store.readStandIns() }.getOrDefault(emptyList()).map { s ->
                s to if (s.files == 0) emptyList() else runCatching { store.readStandInFiles(s.operationId) }.getOrNull()?.takeIf { it.size == s.files }
            }
        }.map { (s, files) ->
            val standIn = StandIn(s.operationId, s.listId, s.chatId, s.text, s.due, s.replyTo, files?.let { StandInFiles.Held(it) } ?: StandInFiles.Lost(s.files),
                StandInState.Unconfirmed).apply { mayBeClosed = s.mayBeClosed }
            if (standIns.putIfAbsent(standIn.rowId, standIn) == null) standIn.held.forEachIndexed { place, file -> host.hold(ScheduledFiles.idOf(standIn.rowId, place), file) }
            s
        }
        read = true
        keep()
        if (kept.isEmpty()) return
        log("live restored stand_ins=${kept.size}")
        host.publish("recall")
        for (s in kept) scope.launch { settle(ScheduledStatus.idOf(s.operationId)) }
    }

    /**
     * A stand-in whose row the server has sent ([rows], the replica's now) is settled by it, however its answer went (the PC's RefreshAsync). Every publish
     * asks, so the rows are read only while a stand-in waits: the view makes its list of them on first use.
     */
    fun settleByRows(rows: () -> List<Pair<String, ScheduledRow>>) {
        if (standIns.isEmpty()) return
        for ((_, row) in rows()) if (free(row.id) != null && unstand(row.id) != null) log("live scheduled settled by=row")
    }

    /** The stand-ins of [chatIds] whose row is not among [rows] yet, to draw in its place. */
    fun drawn(chatIds: Collection<String>, rows: List<ScheduledRow>): List<StandIn> =
        standIns.values.filter { s -> s.state != StandInState.Returning && s.chatId in chatIds && rows.none { it.id == s.rowId } }

    // The create, under the operation the stand-in was made with: asked again (Try again), the server answers the same row, so it is made once.
    private suspend fun create(rowId: String) {
        val standIn = standIns[rowId] ?: return
        val held = standIn.held
        // Its files up first, as a send's go. Only a stand-in never asked has files to upload (Try again with files asks as a new one), so one that can't go
        // up made nothing: the words and files come back.
        val uploads = if (held.isEmpty()) null else try {
            held.map { file -> ScheduledUpload(port.upload(file), file.width, file.height) }
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            log("live scheduled upload failed type=${e.javaClass.simpleName} files=${held.size}")
            refused(rowId, (e as? ServerRefused)?.error?.message?.ifBlank { null } ?: COULD_NOT_SCHEDULE)
            return
        }
        if (uploads != null) log("live scheduled files count=${uploads.size}")
        val answer = try {
            port.create(ScheduledCreateParams(standIn.operationId, standIn.chatId, standIn.text, standIn.due, standIn.replyTo, files = uploads))
        } catch (e: ServerRefused) {
            if (e.error.done) { unstand(rowId); host.publish("schedule") } else refused(rowId, e.error.message.ifBlank { COULD_NOT_SCHEDULE })
            return
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            // Lost, or an answer that came and could not be read: kept or not, the server's journal says.
            settle(rowId)
            return
        }
        answered(rowId, answer)
    }

    private suspend fun answered(rowId: String, answer: ScheduledAnswer) {
        // Done: the server's row is in the replica already or on its way (it is committed before the answer), and is drawn in the stand-in's place.
        if (answer.status == ScheduledStatus.Done) {
            unstand(rowId)
            host.publish("schedule")
            return
        }
        refused(rowId, answer.message?.ifBlank { null } ?: COULD_NOT_SCHEDULE)
    }

    // The server will not keep it: its words go back to the draft or stay as a Not sent row with the server's [words], and its files
    // stay as Not sent rows of their own for the same words, which are then the report. Held from every command and settling meanwhile, the
    // stand-in goes only once its words and files are kept on the phone: kept nowhere, its record stays, and the next start asks the journal and
    // gives them back again.
    private suspend fun refused(rowId: String, words: String) {
        val standIn = free(rowId)?.takeIf { move(it, StandInState.Returning) } ?: return
        val wordsKept = standIn.text.isBlank() ||
            host.wordsBack(LaterWords(standIn.listId, standIn.chatId, standIn.text, replyOf(standIn.replyTo, null, standIn.chatId)), words, words)
        val filesKept = standIn.held.isEmpty() || host.filesBack(LaterFiles(standIn.listId, standIn.chatId, standIn.held), words)
        if (wordsKept && filesKept) unstand(rowId)
        host.publish("schedule")
    }

    // Words and files that came back for nobody to take: [words] to their draft, or a Not sent row with nothing to say beyond it, and [files] Not sent rows.
    // [said]: what was said with a copy, which its files' rows say too, since the original may still send them or may have partly gone.
    private suspend fun backUntaken(listId: String, chatId: String, words: String, reply: DraftReply?, files: List<OutgoingFile>, said: String? = null) {
        if (words.isNotBlank()) host.wordsBack(LaterWords(listId, chatId, words, reply), null, null)
        if (files.isNotEmpty()) host.filesBack(LaterFiles(listId, chatId, files), said)
    }

    // A create whose answer was lost, asked of the server's journal a few times; the row arriving in the replica settles it too. Still unknown after that, it
    // waits for the person, never made again by itself.
    private suspend fun settle(rowId: String) {
        val operation = standIns[rowId]?.operationId ?: return
        val said = journal.ask(operation, CREATE_WAITS) { standIns.containsKey(rowId) }
        // Gone meanwhile, or one a command holds now, which is settled by its command.
        val standIn = free(rowId) ?: return
        when {
            said is Journaled.Done && !standIn.mayBeClosed -> answered(rowId, said.answer(ScheduledAnswer.serializer()) ?: ScheduledAnswer(ScheduledStatus.Done))
            said is Journaled.Refused -> refused(rowId, said.message.ifBlank { null } ?: COULD_NOT_SCHEDULE)
            else -> {
                if (standIn.state == StandInState.Asking) move(standIn, StandInState.Unconfirmed)
                host.publish("schedule")
            }
        }
    }

    /**
     * Cancels a kept message. One the server never confirmed is closed for good (rev 0), so the lost create can never make it, under an operation fixed by
     * the stand-in: a press whose answer was lost and a second press are one command, as the PC's DiscardStandIn sends it.
     */
    fun cancel(rowId: String): Job = scope.launch {
        val standIn = standIns[rowId] ?: run { command(Methods.ScheduledCancel, rowId, host.rev(rowId)).took(); return@launch }
        if (!claim(standIn, StandInState.Closing)) return@launch
        val answer = try {
            discard(standIn, Methods.ScheduledCancel, discardCancel(standIn)).took()
        } catch (e: Throwable) {
            move(standIn, StandInState.Unconfirmed)
            throw e
        }
        if (answer == null) { move(standIn, StandInState.Unconfirmed); return@launch }
        unstand(rowId)
        // Gone from the server already (sent, or cancelled elsewhere): said, rather than the row just going.
        if (answer.status == ScheduledStatus.Retired) host.notice(SCHEDULED_GONE)
        host.publish("schedule")
    }

    /**
     * Sends a kept message now. One the server never confirmed (its Try again) is asked for again under its first operation, so it is made once, for its
     * own time; a time already passed is refused and its words come back.
     */
    fun sendNow(rowId: String): Job = scope.launch {
        val standIn = standIns[rowId] ?: run { command(Methods.ScheduledSendNow, rowId, host.rev(rowId)).took(); return@launch }
        if (!waiting(standIn)) return@launch
        // Asked again without its files, a server that never had it would keep the words alone.
        if (standIn.files is StandInFiles.Lost) { host.notice(SCHEDULED_FILES_LOST); return@launch }
        if (standIn.held.isNotEmpty()) {
            if (!claim(standIn, StandInState.Replacing)) return@launch
            host.publish("schedule")
            replace(standIn)
            return@launch
        }
        if (!claim(standIn, StandInState.Asking)) return@launch
        host.publish("schedule")
        create(rowId)
    }

    // Try again for a stand-in with files. Never asked again under its first operation: the uploads are new each time, and the server's journal refuses a
    // request that differs from the first, which says nothing of whether the first made the message. Its id is closed for good first (the same discard Edit
    // sends), so whatever the first ask made can no longer go, and only then is the message asked for again as a new one, its files uploaded anew. The
    // discard says what the server still had to send where it made the message, and only that is asked for again: another device may have sent part of it
    // already. An id already gone (sent, or cancelled elsewhere) is not made again; a discard with no answer leaves the stand-in waiting, as it was.
    private suspend fun replace(standIn: StandIn) {
        val closed = when (val commanded = discard(standIn, Methods.ScheduledEdit, discardEdit(standIn))) {
            // What of it went can't be told (Commanded.Took.wordsLost). Asked again, all of it could go twice: it waits for the person instead.
            is Commanded.Took -> commanded.answer.takeUnless { commanded.wordsLost }
                ?: run { host.notice(SCHEDULED_NO_ANSWER); null }
            else -> commanded.took()
        }
        if (closed == null) {
            move(standIn, StandInState.Unconfirmed)
            host.publish("schedule")
            return
        }
        if (closed.status == ScheduledStatus.Retired) { unstand(standIn.rowId); host.notice(SCHEDULED_GONE); host.publish("schedule"); return }
        // No text: the server never made it, and all of it is asked for.
        val left = closed.text
        val text = left?.text ?: standIn.text
        val files = left?.files?.mapNotNull { standIn.held.getOrNull(it.place) } ?: standIn.held
        if (text.isBlank() && files.isEmpty()) { unstand(standIn.rowId); host.publish("schedule"); return }
        log("live scheduled asked_again files=${files.size} of=${standIn.held.size}")
        val again = made(standIn.listId, left?.chatId?.ifBlank { null } ?: standIn.chatId, text, standIn.due, if (left != null) left.replyToId else standIn.replyTo, files)
        // The new one's files are kept before the first one goes from the phone, and the two change places in one write: the server holds nothing of it
        // now, and the app ending at any point leaves one of them kept with its files.
        unplaced += again.operationId
        val placed = try {
            keepFiles(again)
            swap(standIn, again)
        } finally {
            unplaced -= again.operationId
        }
        // Nothing else settles a stand-in being replaced; were it gone all the same, what was left comes back rather than going nowhere.
        if (!placed) {
            backUntaken(again.listId, again.chatId, again.text, replyOf(again.replyTo, null, again.chatId), again.held)
            host.publish("schedule")
            return
        }
        host.publish("schedule")
        // Written before the create leaves: the app ending after it finds the new one kept with its files, never the first, which the server no longer holds
        // and whose Try again would make it a second time. Not written, it is not asked: it waits for the person's Try again.
        if (!writtenBeforeAsking()) {
            move(again, StandInState.Unconfirmed)
            host.notice(SCHEDULED_COULD_NOT_KEEP)
            host.publish("schedule")
            return
        }
        create(again.rowId)
    }

    /**
     * Takes a kept message back for the composer: it is no longer scheduled, and its words come back. Null when it could not be taken back. With no answer
     * the words come back all the same, as a copy, and the message stays to try again: they are never lost with it. A caller gone before the answer (the
     * person left the conversation) can't take them, so they go to [listId]'s draft and composer instead, as a refused Send later's do.
     */
    suspend fun edit(rowId: String, listId: String): TakenBack? {
        val taking = scope.async { take(rowId) }
        try {
            return taking.await()
        } catch (e: CancellationException) {
            scope.launch {
                runCatching { taking.await() }.getOrNull()?.let { back -> backUntaken(listId, back.chatId ?: listId, back.text, back.reply, back.files, back.said) }
            }
            throw e
        }
    }

    private suspend fun take(rowId: String): TakenBack? {
        val standIn = standIns[rowId] ?: return takeRow(rowId)
        return takeStandIn(standIn)
    }

    // A stand-in taken back: its id closed for good under an operation fixed by the stand-in, as Cancel's is, so a lost create can never make it after. A
    // discard whose answer was lost is asked of the journal (by command): one that took the message back took the server's files with it, and the
    // phone's are then the only copy, so they come back with the words.
    private suspend fun takeStandIn(standIn: StandIn): TakenBack? {
        if (!waiting(standIn)) return null
        val rowId = standIn.rowId
        // Its files are no longer on this phone: an edit with no rev would take away the server's copy, if it made one, with nothing to bring back. It is settled
        // first: once the server's row is here, Edit reads the files back from it.
        if (standIn.files is StandInFiles.Lost) { host.notice(SCHEDULED_FILES_WAIT); scope.launch { settle(rowId) }; return null }
        if (!claim(standIn, StandInState.Closing)) return null
        val commanded = try {
            discard(standIn, Methods.ScheduledEdit, discardEdit(standIn))
        } catch (e: Throwable) {
            move(standIn, StandInState.Unconfirmed)
            throw e
        }
        // Not taken: it waits for the person again.
        if (commanded !is Commanded.Took) move(standIn, StandInState.Unconfirmed)
        val own = takenBack(standIn.text, standIn.chatId, standIn.replyTo, null, standIn.held)
        val took = when (commanded) {
            is Commanded.Took -> commanded
            Commanded.Not -> return null
            // Nobody can say: the words come back as a copy, and the files stay with the message, which may still send them.
            Commanded.Unknown -> { host.notice(SCHEDULED_EDIT_COPY); return own.copy(files = emptyList()) }
        }
        val answer = took.answer
        unstand(rowId)
        host.publish("schedule")
        if (answer.status == ScheduledStatus.Retired) host.notice(SCHEDULED_GONE_COPY)
        // Taken back, but whether some of it went first can't be told: the words come back as a copy, never as the whole message none of which
        // went. Its files with them: the server holds nothing of it now, so the phone's are their only copy.
        if (took.wordsLost) { host.notice(SCHEDULED_PARTLY_COPY); return own.copy(said = SCHEDULED_PARTLY_COPY) }
        // The server's words and files left, where it made the message: the files are the ones this phone holds, by their place.
        return answer.text?.let { t ->
            takenBack(t.text, t.chatId.ifBlank { standIn.chatId }, t.replyToId ?: standIn.replyTo, t.replyPreview, t.files.mapNotNull { standIn.held.getOrNull(it.place) })
        } ?: own
    }

    // A server's row taken back at the rev it was drawn at. Its files are read whole before the edit is asked: the server keeps nothing of a message taken back.
    // One that can't be read leaves it scheduled.
    private suspend fun takeRow(rowId: String): TakenBack? {
        val row = host.row(rowId)
        val read = HashMap<Int, OutgoingFile>()
        for ((place, file) in row?.filesLeft.orEmpty()) {
            read[place] = fileBack(rowId, place, file) ?: run { host.notice(SCHEDULED_FILES_UNREAD); return null }
        }
        if (read.isNotEmpty()) log("live scheduled edit files=${read.size}")
        // An edit whose answer was lost is asked of the journal (by command): one it made took the message and its files away, and the files read here are
        // then their only copy.
        val answer = when (val commanded = command(Methods.ScheduledEdit, rowId, host.rev(rowId))) {
            is Commanded.Took -> commanded.answer
            Commanded.Not -> return null
            Commanded.Unknown -> {
                row ?: run { host.notice(SCHEDULED_NO_ANSWER); return null }
                // Still unknown: the words and files come back as a copy, never lost, and the notice says the original may still send.
                val said = if (read.isEmpty()) SCHEDULED_EDIT_COPY else SCHEDULED_EDIT_COPY_FILES
                host.notice(said)
                return takenBack(row.textLeft, row.chatId, row.replyToId, row.replyPreview, row.filesLeft.mapNotNull { read[it.first] }).copy(said = said)
            }
        }
        // Done with no words left named (a journal that kept no answer): taken as the row was drawn.
        val left = answer.text
            ?: return row?.let { takenBack(it.textLeft, it.chatId, it.replyToId, it.replyPreview, it.filesLeft.mapNotNull { (place, _) -> read[place] }) }
        return takenBack(left.text, left.chatId.ifBlank { row?.chatId }, left.replyToId, left.replyPreview, left.files.mapNotNull { placed -> read[placed.place] })
    }

    private fun takenBack(text: String, chatId: String?, replyTo: String?, preview: String?, files: List<OutgoingFile> = emptyList()): TakenBack {
        val chat = chatId?.ifBlank { null }
        return TakenBack(text, chat, replyOf(replyTo, preview, chat), files)
    }

    // The message [replyTo] (as the server knows it) as a draft or the composer answers it.
    private fun replyOf(replyTo: String?, preview: String?, chatId: String?) =
        replyTo?.let { real -> DraftReply(host.shownId(real), preview?.ifBlank { null }, chatId) }

    // A scheduled message's file as the composer holds one: from the phone's bytes while it has them, else read whole from the server. Null when it can't be.
    private suspend fun fileBack(rowId: String, place: Int, file: ScheduledFile): OutgoingFile? {
        val key = ScheduledFiles.idOf(rowId, place)
        val bytes = host.bytesOf(key)?.takeIf { it.size.toLong() == file.length }
            ?: port.readWhole(scheduledAttachment(rowId, place, file))?.takeIf { it.size.toLong() == file.length }
            ?: return null
        val video = file.mimeType.startsWith("video/", ignoreCase = true)
        val poster = if (video) host.posterOf(key, bytes) else null
        return OutgoingFile(file.name, file.mimeType, bytes, file.width, file.height, if (file.isVoiceNote) file.durationSeconds ?: 0.0 else null, poster)
    }

    // The stand-ins as they are now written on the phone before something is asked of the server for them: true once they are, or before the last run's
    // are read back (nothing of this run's is written until then). The one rule both a take-back's mark and Try again's new stand-in follow.
    private suspend fun writtenBeforeAsking() = !read || withContext(Dispatchers.IO) { persist() }

    // A stand-in's discard (rev 0, under its fixed [operation]). Marked as perhaps closed, and the mark written, before it is asked: the app ending
    // once the server may have taken it back, before any answer, leaves the mark on the phone, so a recalled stand-in is not settled by its create's journal.
    // A definite no took nothing, and puts the mark back as it was; any other answer keeps it (the stand-in goes, or waits for the person: Unknown, or done
    // without its words).
    private suspend fun discard(standIn: StandIn, method: String, operation: String): Commanded {
        val before = standIn.mayBeClosed
        standIn.mayBeClosed = true
        // Not written, nothing is asked: asked anyway, an app ended before the answer would find no mark.
        if (!writtenBeforeAsking()) {
            standIn.mayBeClosed = before
            keep()
            host.notice(SCHEDULED_COULD_NOT_KEEP)
            return Commanded.Not
        }
        return command(method, standIn.rowId, 0, operation, retired = true).also {
            if (it == Commanded.Not && !before) { standIn.mayBeClosed = false; keep() }
        }
    }

    /** What a command on a kept message came to. */
    private sealed interface Commanded {
        /** Done; for a stand-in's discard, gone already too ([ScheduledStatus.Retired]). [journaled]: its answer lost, and this what the journal kept. */
        class Took(val answer: ScheduledAnswer, val journaled: Boolean = false) : Commanded {
            /**
             * A stand-in's discard done with no words left named, where the server says it made the message (its journal keeps no words across a restart,
             * and answers a repeat with that) or where the journal settled it (an older server says nothing either way): what of it went can't be told. Only
             * an answer that came straight back without words means the id was never made.
             */
            val wordsLost get() = answer.status == ScheduledStatus.Done && answer.text == null && (answer.textLost || journaled)
        }
        /** Not done, and said why. */
        data object Not : Commanded
        /** Its answer lost, and the journal could not say what it did: nothing said yet. */
        data object Unknown : Commanded
    }

    // Its answer, with a lost answer's no-answer notice; null when not done.
    private fun Commanded.took(): ScheduledAnswer? = when (this) {
        is Commanded.Took -> answer
        Commanded.Not -> null
        Commanded.Unknown -> { host.notice(SCHEDULED_NO_ANSWER); null }
    }

    // One of edit, cancel and send now on the row drawn at [rev], under [operation]. What the server says is in its answer, not an error: changed elsewhere
    // (the replica redraws it), already on its way, or refused in its own words. An answer lost, or one that came and could not be read, is asked of the
    // server's journal under that same operation, so no caller can forget to. [retired]: a stand-in's discard, where gone already is an answer too.
    private suspend fun command(
        method: String, rowId: String, rev: Long, operation: String = ProtocolSession.newOperationId(), retired: Boolean = false,
    ): Commanded {
        var journaled = false
        val answer = try {
            port.command(method, ScheduledCommandParams(operation, rowId, rev))
        } catch (e: CancellationException) {
            throw e
        } catch (e: ServerRefused) {
            // Marked done, it went (an uncertain refusal reaches here as OutcomeUnknown).
            if (!e.error.done) { host.notice(COULD_NOT_CHANGE_SCHEDULED); return Commanded.Not }
            ScheduledAnswer(ScheduledStatus.Done)
        } catch (e: Exception) {
            if (e !is OutcomeUnknown && e !is kotlinx.serialization.SerializationException) { host.notice(COULD_NOT_CHANGE_SCHEDULED); return Commanded.Not }
            // Bounded: the journal's read waits for a connection, and a stand-in held by this command takes no other until it ends.
            journaled = true
            when (val said = withTimeoutOrNull(journalMillis) { journal.ask(operation, COMMAND_WAITS) } ?: Journaled.Unknown) {
                is Journaled.Done -> said.answer(ScheduledAnswer.serializer()) ?: ScheduledAnswer(ScheduledStatus.Done)
                is Journaled.Refused -> { host.notice(said.message.ifBlank { null } ?: COULD_NOT_CHANGE_SCHEDULED); return Commanded.Not }
                Journaled.Unknown -> return Commanded.Unknown
            }
        }
        return when (answer.status) {
            ScheduledStatus.Done -> Commanded.Took(answer, journaled)
            ScheduledStatus.Retired -> if (retired) Commanded.Took(answer, journaled) else { host.notice(SCHEDULED_GONE); Commanded.Not }
            ScheduledStatus.Conflict -> { host.notice(SCHEDULED_CHANGED); Commanded.Not }
            ScheduledStatus.AlreadySending -> { host.notice(SCHEDULED_ON_ITS_WAY); Commanded.Not }
            else -> { host.notice(answer.message?.ifBlank { null } ?: COULD_NOT_CHANGE_SCHEDULED); Commanded.Not }
        }
    }

    private companion object {
        // A stand-in's discards: one operation for every press, so a press whose answer was lost and the next are one command. Try again with files and Edit
        // both take the message back, under the same one.
        fun discardCancel(standIn: StandIn) = "discard-cancel:" + standIn.operationId
        fun discardEdit(standIn: StandIn) = "discard-edit:" + standIn.operationId

        /** The create's lost answer asked of the journal at once, then 2, 5 and 15 seconds apart; a command's at once, then 2 and 5 seconds apart. */
        val CREATE_WAITS = listOf(0L, 2000L, 5000L, 15_000L)
        val COMMAND_WAITS = listOf(0L, 2000L, 5000L)
        const val COMMAND_JOURNAL_MS = 15_000L

        // Unconfirmed to itself: a recalled stand-in's journal pass ends with it still not confirmed.
        val MOVES = mapOf(
            StandInState.Asking to setOf(StandInState.Unconfirmed, StandInState.Returning),
            StandInState.Unconfirmed to setOf(StandInState.Asking, StandInState.Replacing, StandInState.Unconfirmed, StandInState.Closing, StandInState.Returning),
            StandInState.Replacing to setOf(StandInState.Unconfirmed),
            StandInState.Closing to setOf(StandInState.Unconfirmed),
        )
    }
}

/** A scheduled message's file as a conversation draws it, read from the server by its place (ScheduledFiles.Attachment). */
internal fun scheduledAttachment(rowId: String, place: Int, file: ScheduledFile): MessageAttachment {
    val mime = file.mimeType.lowercase()
    val type = when {
        mime.startsWith("image/") -> "img"
        mime.startsWith("video/") -> "video"
        file.isVoiceNote || mime.startsWith("audio/") -> "audio"
        else -> "file"
    }
    return MessageAttachment(file.name, type, file.mimeType, file.length, file.isVoiceNote, isGif = mime == "image/gif", id = ScheduledFiles.idOf(rowId, place),
        width = file.width?.toDouble(), height = file.height?.toDouble(), durationSeconds = file.durationSeconds)
}

private fun scheduledFileOf(file: OutgoingFile) =
    ScheduledFile(file.name, file.mimeType, file.bytes.size.toLong(), file.isVoiceNote, file.voiceSeconds, file.width, file.height)
